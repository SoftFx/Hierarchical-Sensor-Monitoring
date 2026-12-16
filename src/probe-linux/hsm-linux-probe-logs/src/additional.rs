//! The configurations of other products the agent ships beside its own (#2118 part 6c, "one agent,
//! many products").
//!
//! The host's administrator lists the keys of the other products the agent may serve (part 6a,
//! [`crate::product_keys`]); the agent fetches each one's configuration with that product's own
//! key and `?as=additional` ([`PATH`]), which the server tags with the product (part 6b): every
//! file is `<tag>-<name>.json`, every component id and every input `<tag>-<id>`, every secret key
//! `<tag>.<key>`, every known source `<tag>-src-<id>`, where the tag is `p` and the first 8 hex
//! digits of the product's id ([`is_tag`]). So they load into one Vector folder, with one secrets
//! file, beside the agent's own configuration, whose names never start that way.
//!
//! The probe hands them to the helper in one file beside its own handover ([`FILE_NAME`],
//! [`render`]): `{"products": [{"tag", "product", "configuration"}]}`, the products it ships now.
//! The helper takes each one alone ([`parse`]): a product whose entry is not a configuration,
//! breaks a rule of [`HostConfiguration::check`] or names anything without its tag
//! ([`check_tagged`]) is refused alone, and the own configuration and the other products go on.
//! [`merge`] puts the ones taken beside the own configuration for the applier, which tries every
//! file on top of what is in effect, so a file Vector refuses is refused alone too.
//!
//! A product no longer in the file (its key removed, refused by the server, or without
//! `canSendLogs`) goes: its files and secrets are removed with the next apply, and its read
//! positions (`<data_dir>/<tag>-src-*`) once Vector runs without them ([`Served`]).

use std::collections::{BTreeMap, BTreeSet};

use serde_json::Value;

use crate::host_config::HostConfiguration;

/// The handover file beside the own one (`host-configuration.json`), in the probe's
/// `product-logs` folder.
pub const FILE_NAME: &str = "additional-configurations.json";
/// Where an additional product's configuration is fetched, with that product's key (part 6b): the
/// Linux agent's, and the Windows agent's (part 6c-2, its C++ `kAdditionalPath`).
pub const PATH: &str = "/api/agent/log-configuration?platform=linux&as=additional";
pub const WINDOWS_PATH: &str = "/api/agent/log-configuration?platform=windows&as=additional";
/// The most the probe hands over for all additional products together: the size of one own
/// configuration it fetches (`log_configuration::MAX_BYTES`), so the probe's memory budget holds.
pub const MAX_HANDOVER_BYTES: usize = 4 << 20;
/// How often each additional product's configuration is fetched: the directive names the own
/// product's version only, so the agent asks, and applies only what changed.
pub const POLL_SECS: u64 = 60;
/// Up to this much is added to each wait, so the agents of a fleet do not ask at once.
pub const POLL_JITTER_SECS: u64 = 15;
/// The prefix of a source's component id, and of the folder Vector keeps its read positions in:
/// `src-<id>` for the own product, `<tag>-src-<id>` for an additional one.
pub const SOURCE_PREFIX: &str = "src-";
/// The longest product name kept (the server's display name).
const MAX_PRODUCT_CHARS: usize = 200;

/// Whether `text` is a product's tag: `p` and 8 lower-case hex digits.
pub fn is_tag(text: &str) -> bool {
    let bytes = text.as_bytes();
    bytes.len() == 9
        && bytes[0] == b'p'
        && bytes[1..]
            .iter()
            .all(|b| b.is_ascii_digit() || (b'a'..=b'f').contains(b))
}

/// The tag `name` begins with: `<tag>-…` (a file, a component id, a known source) or `<tag>.…`
/// (a secret key). `None` for an own name: those never start with `p` and a hex digit.
pub fn tag_of_name(name: &str) -> Option<&str> {
    let tag = name.get(..9)?;
    let next = name.as_bytes().get(9)?;
    (is_tag(tag) && (*next == b'-' || *next == b'.') && name.len() > 10).then_some(tag)
}

/// The tag of a read-position folder (`<tag>-src-<id>`, the folder Vector keeps for the source
/// `<tag>-src-<id>`); `None` for any other folder.
pub fn tag_of_source_folder(name: &str) -> Option<&str> {
    let tag = tag_of_name(name)?;
    name[tag.len()..]
        .strip_prefix('-')
        .is_some_and(|rest| rest.starts_with(SOURCE_PREFIX))
        .then_some(tag)
}

/// Every place `spec` names a component or a secret, with what it is: the ids of its sources,
/// transforms and sinks, their inputs, and each `SECRET[store.<key>]` (the key).
fn names_of_spec(spec: &Value, out: &mut Vec<(&'static str, String)>) {
    for section in ["sources", "transforms", "sinks"] {
        let Some(Value::Object(components)) = spec.get(section) else {
            continue;
        };
        for (id, component) in components {
            out.push(("component", id.clone()));
            if let Some(Value::Array(inputs)) = component.get("inputs") {
                for input in inputs {
                    out.push(("input", input.as_str().unwrap_or_default().to_string()));
                }
            }
        }
    }
    secrets_named(spec, out);
}

fn secrets_named(value: &Value, out: &mut Vec<(&'static str, String)>) {
    match value {
        Value::String(text) => {
            let mut rest = text.as_str();
            while let Some(at) = rest.find("SECRET[") {
                rest = &rest[at + "SECRET[".len()..];
                let reference = rest.split(']').next().unwrap_or_default();
                let key = reference.strip_prefix("store.").unwrap_or_default();
                out.push(("secret reference", key.to_string()));
            }
        }
        Value::Array(items) => items.iter().for_each(|item| secrets_named(item, out)),
        Value::Object(map) => map.values().for_each(|item| secrets_named(item, out)),
        _ => {}
    }
}

/// Every name of `configuration` the helper keys on, with what it is.
fn names_of(configuration: &HostConfiguration) -> Vec<(&'static str, String)> {
    let mut names = Vec::new();
    for file in &configuration.files {
        names.push(("file", file.name.clone()));
        names_of_spec(&file.spec, &mut names);
    }
    for key in configuration.secrets.0.keys() {
        names.push(("secret key", key.clone()));
    }
    for id in configuration.known_sources.iter().flatten() {
        names.push(("known source", id.clone()));
    }
    names
}

/// Every name of `configuration` carries `tag` (secret keys and references `<tag>.…`, every other
/// name `<tag>-…`), so it can neither clash with nor read from the own configuration or another
/// product's: a product's transform that took an own source as input would send the own
/// product's lines to the other product's store.
pub fn check_tagged(configuration: &HostConfiguration, tag: &str) -> Result<(), String> {
    for (what, name) in names_of(configuration) {
        let separator = if what.starts_with("secret") { '.' } else { '-' };
        let tagged = name
            .strip_prefix(tag)
            .and_then(|rest| rest.strip_prefix(separator))
            .is_some_and(|rest| !rest.is_empty());
        if !tagged {
            return Err(format!(
                "{what} '{}' does not carry the product's tag {tag}",
                printable(&name, 80)
            ));
        }
    }
    Ok(())
}

/// The tag every name of an additional configuration carries: `Ok(None)` when it names nothing
/// (an empty configuration), an error when its names carry no tag or more than one.
pub fn tag_of(configuration: &HostConfiguration) -> Result<Option<String>, String> {
    let names = names_of(configuration);
    let Some((_, first)) = names.first() else {
        return Ok(None);
    };
    let tag = tag_of_name(first)
        .ok_or_else(|| {
            format!(
                "'{}' carries no product tag: not an additional configuration",
                printable(first, 80)
            )
        })?
        .to_string();
    check_tagged(configuration, &tag)?;
    Ok(Some(tag))
}

/// Text from outside for a report: control characters replaced by `?`, at most `max` characters.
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

/// A product name as the reports show it.
pub fn product_name(name: &str) -> String {
    printable(name, MAX_PRODUCT_CHARS)
}

/// One additional product the helper takes.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Product {
    pub tag: String,
    /// Its name, as the key check reported it: for the reports only.
    pub product: String,
    pub configuration: HostConfiguration,
}

/// An entry of the handover the helper refuses: the product, if it could tell, and why.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Refused {
    pub tag: String,
    pub product: String,
    pub reason: String,
}

/// The handover as the helper takes it: the products taken, and the entries refused alone.
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct Handover {
    pub products: Vec<Product>,
    pub refused: Vec<Refused>,
}

impl Handover {
    /// Every tag the handover names, taken or refused: the products whose read positions stay.
    pub fn tags(&self) -> BTreeSet<String> {
        self.products
            .iter()
            .map(|p| p.tag.clone())
            .chain(self.refused.iter().map(|r| r.tag.clone()))
            .filter(|tag| is_tag(tag))
            .collect()
    }
}

/// The handover's text: `{"products": [...]}`. A text that is not that object is refused as a
/// whole; an entry that is not a product's configuration is refused alone ([`Handover::refused`]).
pub fn parse(text: &str) -> Result<Handover, String> {
    let value: Value = serde_json::from_str(text)
        .map_err(|error| format!("not an additional configurations file: {error}"))?;
    let entries = match value.get("products") {
        Some(Value::Array(entries)) if value.as_object().is_some_and(|o| o.len() == 1) => entries,
        _ => {
            return Err("not an additional configurations file: one field, products, a list".into())
        }
    };
    let mut handover = Handover::default();
    let mut seen = BTreeSet::new();
    for (index, entry) in entries.iter().enumerate() {
        let tag = entry
            .get("tag")
            .and_then(Value::as_str)
            .unwrap_or_default()
            .to_string();
        let product = product_name(
            entry
                .get("product")
                .and_then(Value::as_str)
                .unwrap_or_default(),
        );
        let shown = if product.is_empty() {
            format!("entry {}", index + 1)
        } else {
            product.clone()
        };
        let taken = (|| {
            if !is_tag(&tag) {
                return Err("its tag is not p and 8 lower-case hex digits".to_string());
            }
            if !seen.insert(tag.clone()) {
                return Err(format!("the tag {tag} is given twice"));
            }
            let configuration: HostConfiguration =
                serde_json::from_value(entry.get("configuration").cloned().unwrap_or(Value::Null))
                    .map_err(|error| format!("not a host configuration: {error}"))?;
            configuration.check()?;
            check_tagged(&configuration, &tag)?;
            Ok(configuration)
        })();
        match taken {
            Ok(configuration) => handover.products.push(Product {
                tag,
                product: shown,
                configuration,
            }),
            Err(reason) => handover.refused.push(Refused {
                tag,
                product: shown,
                reason,
            }),
        }
    }
    Ok(handover)
}

/// Read the handover from `path` as the own one is read (a regular file, no link, nobody but its
/// owner may read it, owned by one of `owners`). `Ok(None)`: there is none (no additional
/// product).
#[cfg(unix)]
pub fn read_from(path: &std::path::Path, owners: &[u32]) -> Result<Option<Handover>, String> {
    use std::os::unix::fs::MetadataExt;
    let (metadata, text) = match crate::policy::read_regular(path, MAX_HANDOVER_BYTES as u64) {
        Ok(read) => read,
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => return Ok(None),
        Err(error) => return Err(format!("cannot read {}: {error}", path.display())),
    };
    if metadata.mode() & 0o077 != 0 {
        return Err(format!(
            "{} is readable by others (mode {:o}); it holds the log store's logins",
            path.display(),
            metadata.mode() & 0o7777
        ));
    }
    if !owners.contains(&metadata.uid()) {
        return Err(format!(
            "{} is owned by uid {}, not by root or the probe",
            path.display(),
            metadata.uid()
        ));
    }
    parse(&text).map(Some)
}

/// The own configuration with `products` beside it, for the applier: their files and secrets
/// added, the version and the known sources the own ones (the additional products' known sources
/// are in [`Served`]). A product with a file name or a secret key the own configuration has too is
/// left out, with why (the server never makes one: an own name never carries a tag). A container
/// two products' sources name is read once ([`crate::claims`]), every source taken as applied.
pub fn merge(own: &HostConfiguration, products: &[&Product]) -> (HostConfiguration, Vec<Refused>) {
    let (decided, refused) = merge_with(own, products, &|_| Here::default());
    (decided.configuration, refused)
}

/// How the files of a configuration are in effect on this host, for the claims
/// ([`crate::claims::decide`]): component ids of sources.
#[derive(Clone, Debug, Default)]
pub struct Here {
    /// The sources that read nothing here.
    pub not_applied: BTreeSet<String>,
    /// The sources whose file Vector refuses: the version it keeps runs, and the claims cannot
    /// change it.
    pub fixed: BTreeSet<String>,
}

/// [`merge`], with the claims decided on the configuration as it is in effect on this host:
/// `in_effect` is given the merged configuration before the claims, may change it to what runs
/// here (a container source's file Vector refused, as the version it keeps), and says which
/// sources are not applied and which cannot change. The caller puts back what it changed. Also
/// returns what the claims report.
pub fn merge_with(
    own: &HostConfiguration,
    products: &[&Product],
    in_effect: &dyn Fn(&mut HostConfiguration) -> Here,
) -> (crate::claims::Decided, Vec<Refused>) {
    let mut merged = own.clone();
    let mut refused = Vec::new();
    let mut names = BTreeMap::new();
    for product in products {
        let clash = product
            .configuration
            .files
            .iter()
            .map(|file| file.name.as_str())
            .find(|name| merged.files.iter().any(|file| file.name == *name))
            .map(|name| format!("file '{name}' is the agent's own product's too"))
            .or_else(|| {
                product
                    .configuration
                    .secrets
                    .0
                    .keys()
                    .find(|key| merged.secrets.0.contains_key(*key))
                    .map(|key| format!("secret key '{key}' is the agent's own product's too"))
            });
        if let Some(reason) = clash {
            refused.push(Refused {
                tag: product.tag.clone(),
                product: product.product.clone(),
                reason,
            });
            continue;
        }
        names.insert(product.tag.clone(), product.product.clone());
        merged
            .files
            .extend(product.configuration.files.iter().cloned());
        merged.secrets.0.extend(
            product
                .configuration
                .secrets
                .0
                .iter()
                .map(|(key, value)| (key.clone(), value.clone())),
        );
    }
    let here = in_effect(&mut merged);
    let decided = crate::claims::decide(
        &merged,
        &names,
        &|id| !here.not_applied.contains(id),
        &|id| here.fixed.contains(id),
    );
    (decided, refused)
}

/// Each additional product's name by its tag, for the reports of [`crate::claims`].
pub fn product_names(handover: &Handover) -> BTreeMap<String, String> {
    handover
        .products
        .iter()
        .map(|p| (p.tag.clone(), p.product.clone()))
        .collect()
}

/// What the read-position sweep knows of the additional products. The read positions of an own
/// source (`src-*`) follow the own configuration's `knownSources` as before; those of an
/// additional product's source (`<tag>-src-*`) follow its product: a product the agent still
/// serves keeps them per its own `knownSources` (none named: none go), and the folders of a tag no
/// product has any more go once Vector runs without them. `tags: None` (an agent with no handover
/// it could read yet) leaves every tagged folder as it is.
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct Served {
    /// Tag -> the product's `knownSources` (`None`: it names none).
    pub tags: Option<BTreeMap<String, Option<BTreeSet<String>>>>,
}

impl Served {
    /// The additional products of `handover`: every tag it names, taken or refused (a refused
    /// entry keeps its product's read positions: it may be taken again), each taken one with its
    /// known sources.
    pub fn of(handover: &Handover) -> Served {
        let mut tags: BTreeMap<String, Option<BTreeSet<String>>> =
            handover.tags().into_iter().map(|tag| (tag, None)).collect();
        for product in &handover.products {
            tags.insert(
                product.tag.clone(),
                product.configuration.known_sources.clone(),
            );
        }
        Served { tags: Some(tags) }
    }

    /// Every known source of the products served.
    pub fn known_sources(&self) -> impl Iterator<Item = &String> {
        self.tags
            .iter()
            .flatten()
            .flat_map(|(_, known)| known.iter().flatten())
    }

    /// Whether the read positions folder `name` (`<tag>-src-*`) may go when no source in effect,
    /// sent or known has it: its tag is served no more, or its product names its known sources.
    /// `false` for an own folder and while the products are not known.
    pub fn may_sweep(&self, name: &str) -> bool {
        let (Some(tags), Some(tag)) = (&self.tags, tag_of_source_folder(name)) else {
            return false;
        };
        match tags.get(tag) {
            None => true,
            Some(known) => known.is_some(),
        }
    }
}

/// What [`render`] writes before the entries and after them.
const RENDERED_HEAD: &str = "{\"products\":[";
const RENDERED_TAIL: &str = "]}\n";

/// The bytes [`render`] adds around the entries.
pub const RENDERED_ENVELOPE_BYTES: usize = RENDERED_HEAD.len() + RENDERED_TAIL.len();

/// The handover's text for `products` (tag, product name, the configuration's JSON text as the
/// server sent it and the probe checked it).
pub fn render<'a>(products: impl IntoIterator<Item = (&'a str, &'a str, &'a str)>) -> String {
    let mut text = String::from(RENDERED_HEAD);
    for (index, (tag, product, configuration)) in products.into_iter().enumerate() {
        if index > 0 {
            text.push(',');
        }
        text.push_str("{\"tag\":");
        text.push_str(&Value::String(tag.to_string()).to_string());
        text.push_str(",\"product\":");
        text.push_str(&Value::String(product.to_string()).to_string());
        text.push_str(",\"configuration\":");
        text.push_str(configuration.trim());
        text.push('}');
    }
    text.push_str(RENDERED_TAIL);
    text
}

/// What one entry adds to [`render`]'s text, the comma before it included (one byte more than
/// the first entry adds): its names as JSON writes them, escapes and all, so a probe that keeps
/// [`RENDERED_ENVELOPE_BYTES`] plus these within [`MAX_HANDOVER_BYTES`] writes a file the helper
/// reads (#2118 part 6c).
pub fn rendered_entry_len(tag: &str, product: &str, configuration: &str) -> usize {
    let json = |text: &str| Value::String(text.to_string()).to_string().len();
    ",{\"tag\":".len()
        + json(tag)
        + ",\"product\":".len()
        + json(product)
        + ",\"configuration\":".len()
        + configuration.trim().len()
        + "}".len()
}

/// The entries of a handover the probe wrote before (tag, product, configuration text), to start
/// from after a restart; entries it cannot read are left out.
pub fn entries_of(text: &str) -> Vec<(String, String, String)> {
    let Ok(value) = serde_json::from_str::<Value>(text) else {
        return Vec::new();
    };
    let Some(Value::Array(entries)) = value.get("products") else {
        return Vec::new();
    };
    entries
        .iter()
        .filter_map(|entry| {
            let tag = entry.get("tag")?.as_str()?;
            let product = entry.get("product")?.as_str()?;
            let configuration = entry.get("configuration")?;
            is_tag(tag).then(|| {
                (
                    tag.to_string(),
                    product.to_string(),
                    configuration.to_string(),
                )
            })
        })
        .collect()
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::host_config::{ConfigFile, Secrets};
    use serde_json::json;

    pub(crate) fn tagged(tag: &str, version: &str, source: &str) -> HostConfiguration {
        HostConfiguration {
            version: version.into(),
            files: vec![ConfigFile {
                name: format!("{tag}-source-{source}.json"),
                version: "r1".into(),
                spec: json!({
                    "sources": {format!("{tag}-src-{source}"): {"type": "file", "include": ["/var/log/hsm/a/*.log"], "maxLineBytes": 102400}},
                    "sinks": {format!("{tag}-store-short"): {
                        "type": "http", "inputs": [format!("{tag}-src-{source}")],
                        "uri": "https://logs.example.com/insert/jsonline",
                        "auth": {"strategy": "basic", "user": format!("SECRET[store.{tag}.short_user]"), "password": format!("SECRET[store.{tag}.short_password]")}
                    }}
                }),
            }],
            secrets: Secrets(
                [
                    (format!("{tag}.short_user"), "u".to_string()),
                    (
                        format!("{tag}.short_password"),
                        "not-a-real-password".to_string(),
                    ),
                ]
                .into(),
            ),
            known_sources: Some([format!("{tag}-src-old")].into()),
        }
    }

    #[test]
    fn tags_are_p_and_eight_lower_case_hex_digits() {
        assert!(is_tag("p2038a1d4"));
        for bad in [
            "p2038A1D4",
            "q2038a1d4",
            "p2038a1d",
            "p2038a1d4x",
            "pipeline1",
            "",
        ] {
            assert!(!is_tag(bad), "{bad}");
        }
        assert_eq!(tag_of_name("p2038a1d4-src-root"), Some("p2038a1d4"));
        assert_eq!(tag_of_name("p2038a1d4.short_user"), Some("p2038a1d4"));
        for own in [
            "pipeline.json",
            "src-root",
            "p-route",
            "short_user",
            "p2038a1d4-",
            "p2038a1d4",
        ] {
            assert_eq!(tag_of_name(own), None, "{own}");
        }
        assert_eq!(
            tag_of_source_folder("p2038a1d4-src-root"),
            Some("p2038a1d4")
        );
        assert_eq!(tag_of_source_folder("p2038a1d4-stamp-root"), None);
        assert_eq!(tag_of_source_folder("src-root"), None);
    }

    #[test]
    fn the_servers_additional_golden_carries_one_tag_everywhere() {
        let text = include_str!(
            "../../../../tests/contracts/product-logs/host-configuration.additional.json"
        );
        let configuration = HostConfiguration::parse(text).unwrap();
        assert_eq!(
            tag_of(&configuration).unwrap().as_deref(),
            Some("p2038a1d4")
        );
        let own = HostConfiguration::parse(include_str!(
            "../../../../tests/contracts/product-logs/host-configuration.json"
        ))
        .unwrap();
        assert!(tag_of(&own).is_err(), "the own answer carries no tag");
    }

    type Change = Box<dyn Fn(&mut HostConfiguration)>;

    #[test]
    fn a_name_without_the_tag_is_refused_with_what_it_is() {
        let tag = "p00000001";
        let good = tagged(tag, "v1", "app");
        assert_eq!(check_tagged(&good, tag), Ok(()));
        let cases: Vec<(&str, Change)> = vec![
            (
                "file",
                Box::new(|c| c.files[0].name = "source-app.json".into()),
            ),
            (
                "input 'src-own'",
                Box::new(|c| {
                    c.files[0].spec["sinks"]["p00000001-store-short"]["inputs"] = json!(["src-own"])
                }),
            ),
            (
                "component 'src-app'",
                Box::new(|c| {
                    let source = c.files[0].spec["sources"]["p00000001-src-app"].take();
                    c.files[0].spec["sources"] = json!({"src-app": source});
                }),
            ),
            (
                "secret reference 'short_user'",
                Box::new(|c| {
                    c.files[0].spec["sinks"]["p00000001-store-short"]["auth"]["user"] =
                        json!("SECRET[store.short_user]")
                }),
            ),
            (
                "secret key 'p00000002.x'",
                Box::new(|c| {
                    c.secrets.0.insert("p00000002.x".into(), "v".into());
                }),
            ),
            (
                "known source 'src-own'",
                Box::new(|c| c.known_sources = Some(["src-own".to_string()].into())),
            ),
        ];
        for (what, change) in cases {
            let mut configuration = good.clone();
            change(&mut configuration);
            let error = check_tagged(&configuration, tag).unwrap_err();
            assert!(error.contains(what), "{what}: {error}");
        }
        assert_eq!(tag_of(&HostConfiguration::default()), Ok(None));
    }

    /// The probe's budget counts what the file will hold: escaped names included.
    #[test]
    fn the_rendered_length_of_entries_is_what_render_writes() {
        let a = serde_json::to_string(&tagged("p0000000a", "va", "app")).unwrap();
        let b = serde_json::to_string(&tagged("p0000000b", "vb", "web")).unwrap();
        let products = [
            ("p0000000a", "Bill\"ing\\ \u{1}é", a.as_str()),
            ("p0000000b", "\"\"\"\"", b.as_str()),
        ];
        let entries: usize = products
            .iter()
            .map(|(tag, product, text)| rendered_entry_len(tag, product, text))
            .sum();
        assert_eq!(
            RENDERED_ENVELOPE_BYTES + entries,
            render(products).len() + 1,
            "the first entry has no comma"
        );
        assert_eq!(render([]).len(), RENDERED_ENVELOPE_BYTES);
    }

    fn entry(tag: &str, product: &str, configuration: &HostConfiguration) -> String {
        render([(
            tag,
            product,
            serde_json::to_string(configuration).unwrap().as_str(),
        )])
    }

    #[test]
    fn a_bad_entry_is_refused_alone_and_a_bad_file_as_a_whole() {
        let a = tagged("p0000000a", "va", "app");
        let b = tagged("p0000000b", "vb", "web");
        let mut text = render([
            (
                "p0000000a",
                "Billing",
                serde_json::to_string(&a).unwrap().as_str(),
            ),
            (
                "p0000000b",
                "Gateway",
                serde_json::to_string(&b).unwrap().as_str(),
            ),
            // Tagged with another product's tag.
            (
                "p0000000c",
                "Shop",
                serde_json::to_string(&b).unwrap().as_str(),
            ),
            (
                "P0000000D",
                "Bad tag",
                serde_json::to_string(&b).unwrap().as_str(),
            ),
            (
                "p0000000a",
                "Again",
                serde_json::to_string(&a).unwrap().as_str(),
            ),
        ]);
        let handover = parse(&text).unwrap();
        let taken: Vec<_> = handover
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
            taken,
            [
                ("p0000000a", "Billing", "va"),
                ("p0000000b", "Gateway", "vb")
            ]
        );
        let refused: Vec<_> = handover
            .refused
            .iter()
            .map(|r| (r.product.as_str(), r.reason.as_str()))
            .collect();
        assert_eq!(refused.len(), 3, "{refused:?}");
        assert!(refused[0]
            .1
            .contains("does not carry the product's tag p0000000c"));
        assert!(refused[1].1.contains("not p and 8 lower-case hex digits"));
        assert!(refused[2].1.contains("given twice"));
        // The refused entries with a tag keep their products' read positions.
        assert_eq!(
            handover.tags(),
            ["p0000000a", "p0000000b", "p0000000c"]
                .map(String::from)
                .into()
        );
        // No secret value in what is said of a refusal.
        assert!(!format!("{:?}", handover.refused).contains("not-a-real-password"));

        text = "{\"products\": {}}".into();
        assert!(parse(&text).is_err());
        assert!(parse("not json").is_err());
        assert!(parse("{\"products\": [], \"more\": 1}").is_err());
        assert_eq!(parse("{\"products\": []}").unwrap(), Handover::default());
    }

    #[test]
    fn the_rendered_handover_reads_back_as_it_was_given() {
        let a = tagged("p0000000a", "va", "app");
        let text = entry("p0000000a", "Bill \"ing\"\n", &a);
        let handover = parse(&text).unwrap();
        assert_eq!(handover.products[0].configuration, a);
        assert_eq!(handover.products[0].product, "Bill \"ing\"");
        let entries = entries_of(&text);
        assert_eq!(entries.len(), 1);
        assert_eq!(entries[0].0, "p0000000a");
        assert_eq!(HostConfiguration::parse(&entries[0].2).unwrap(), a);
        assert!(entries_of("garbage").is_empty());
    }

    #[test]
    fn products_merge_beside_the_own_configuration_and_a_clash_is_refused() {
        let own = HostConfiguration::parse(include_str!(
            "../../../../tests/contracts/product-logs/host-configuration.json"
        ))
        .unwrap();
        let a = Product {
            tag: "p0000000a".into(),
            product: "Billing".into(),
            configuration: tagged("p0000000a", "va", "app"),
        };
        let mut clash = Product {
            tag: "p0000000b".into(),
            product: "Gateway".into(),
            configuration: tagged("p0000000b", "vb", "web"),
        };
        clash.configuration.files[0].name = own.files[0].name.clone();
        let (merged, refused) = merge(&own, &[&a, &clash]);
        assert_eq!(merged.version, own.version);
        assert_eq!(merged.known_sources, own.known_sources);
        assert_eq!(merged.files.len(), own.files.len() + 1);
        assert_eq!(merged.secrets.0.len(), own.secrets.0.len() + 2);
        assert!(merged.check().is_ok());
        assert_eq!(refused.len(), 1);
        assert_eq!(refused[0].tag, "p0000000b");
        assert!(refused[0].reason.contains("the agent's own product's too"));
    }

    #[test]
    fn a_container_the_own_convention_and_another_products_source_name_is_read_once() {
        let own = HostConfiguration {
            version: "v".into(),
            files: vec![ConfigFile {
                name: "source-containers.json".into(),
                version: "r1".into(),
                spec: json!({"sources": {"src-containers": {"type": "docker_logs", "includeContainers": ["web-", "app-"]}}}),
            }],
            secrets: Secrets::default(),
            known_sources: None,
        };
        let mut app = tagged("p0000000a", "va", "app");
        app.files[0].spec["sources"]["p0000000a-src-app"] =
            json!({"type": "docker_logs", "includeContainers": ["app-worker-"]});
        let app = Product {
            tag: "p0000000a".into(),
            product: "Billing".into(),
            configuration: app,
        };
        let (merged, refused) = merge(&own, &[&app]);
        assert!(refused.is_empty());
        assert_eq!(
            merged.files[0].spec["sources"]["src-containers"]["excludeContainers"],
            json!(["app-worker-"])
        );
        assert_eq!(merged.files[1], app.configuration.files[0]);
        // The own configuration alone is merged as it is.
        assert_eq!(merge(&own, &[]).0, own);
    }

    #[test]
    fn the_sweep_follows_each_product() {
        let mut handover = Handover::default();
        handover.products.push(Product {
            tag: "p0000000a".into(),
            product: "A".into(),
            configuration: tagged("p0000000a", "va", "app"),
        });
        handover.products.push(Product {
            tag: "p0000000b".into(),
            product: "B".into(),
            configuration: tagged("p0000000b", "vb", "web"),
        });
        handover.products[1].configuration.known_sources = None;
        handover.refused.push(Refused {
            tag: "p0000000c".into(),
            product: "C".into(),
            reason: "x".into(),
        });
        let served = Served::of(&handover);
        assert!(
            served.may_sweep("p0000000a-src-gone"),
            "known sources named"
        );
        assert!(
            !served.may_sweep("p0000000b-src-gone"),
            "none named: none go"
        );
        assert!(!served.may_sweep("p0000000c-src-gone"), "refused: kept");
        assert!(
            served.may_sweep("p0000000d-src-gone"),
            "a product served no more"
        );
        assert!(
            !served.may_sweep("src-own"),
            "own folders are the own rule's"
        );
        assert!(
            !served.may_sweep("p0000000d-buffer"),
            "not a source's folder"
        );
        assert!(
            !Served::default().may_sweep("p0000000d-src-gone"),
            "not known"
        );
        assert_eq!(
            served.known_sources().cloned().collect::<Vec<_>>(),
            ["p0000000a-src-old"]
        );
    }
}
