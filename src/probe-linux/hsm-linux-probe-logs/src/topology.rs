//! What the agent reads of the Vector configuration in effect: the file sources (what files they
//! follow, how they fingerprint them, where their read positions are) and the sinks their events
//! reach.
//!
//! Only the configuration files the agent wrote itself are read, all JSON (the base file and the
//! files of the host configuration, `crate::apply`). Deletion rests on it (ADR-0026 point 12):
//!
//! * condition 1 needs the source's checkpoint folder: `<data_dir>/<source id>`, with the
//!   source's own `data_dir` over the global one;
//! * condition 2 and the fingerprint need the source's `include`/`exclude` and `fingerprint`;
//! * condition 5 needs every sink downstream of the source to be the files sink of point 7: an
//!   `http` sink with end-to-end acknowledgements, a memory buffer that blocks when full, and
//!   `retry_strategy: all`;
//! * condition 6 needs the source's `max_line_bytes`.
//!
//! Every setting that would make Vector's read position mean something other than "these lines
//! were delivered", or the agent's fingerprint differ from Vector's, turns deletion off for the
//! source ([`FileSource::deletion_blockers`]): fail closed. Since the delivery-bound retention
//! (`crate::rule`) that means no file of the source counts as delivered: each goes only after its
//! retention, as an undelivered file.

use std::collections::{BTreeMap, BTreeSet, VecDeque};
use std::path::PathBuf;

use serde_json::{Map, Value};

use crate::fingerprint::{FingerprintSettings, DEFAULT_MAX_LINE_BYTES};

/// What the id of a `file` source that reads a container's log files adds to the id of the source
/// that names the container (`crate::docker_files`); `_` and the container's short id follow, or
/// nothing while there is no container.
pub const CONTAINER_FILES: &str = "__files";

/// The `file` source that reads the container `container` for `source`. Each container has its own:
/// a new configuration closes the files of a source that changed, and the last lines of a
/// container just deleted are read through an open file only.
pub fn container_files(source: &str, container: &str) -> String {
    let short = container.get(..12).unwrap_or(container);
    format!("{source}{CONTAINER_FILES}_{short}")
}

/// The source and the container's short id (empty: none) `id` was made of by [`container_files`].
pub fn container_files_of(id: &str) -> Option<(&str, &str)> {
    if let Some(source) = id.strip_suffix(CONTAINER_FILES) {
        return Some((source, ""));
    }
    let (source, short) = id.rsplit_once('_')?;
    let hex = short.len() == 12 && short.bytes().all(|b| b.is_ascii_hexdigit());
    hex.then_some((source.strip_suffix(CONTAINER_FILES)?, short))
}

/// The source of the configuration a source of Vector's is of.
pub fn configured_source(id: &str) -> &str {
    container_files_of(id).map_or(id, |(source, _)| source)
}

/// What kind of component an id names.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Kind {
    Source,
    Transform,
    Sink,
}

/// One component of the configuration.
#[derive(Clone, Debug)]
pub struct Component {
    pub id: String,
    pub kind: Kind,
    /// `type`.
    pub component_type: String,
    /// `inputs` (transforms and sinks).
    pub inputs: Vec<String>,
    /// The whole table, for the checks.
    pub table: Map<String, Value>,
}

/// The merged configuration: every component of every file.
#[derive(Clone, Debug, Default)]
pub struct Topology {
    /// The global `data_dir`, when a file sets it.
    pub data_dir: Option<PathBuf>,
    pub components: BTreeMap<String, Component>,
}

/// A `file` source, as far as the deletion rule needs it.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct FileSource {
    pub id: String,
    pub include: Vec<String>,
    pub exclude: Vec<String>,
    /// `fingerprint` and `max_line_bytes` (Vector fingerprints with the source's line limit).
    pub fingerprint: FingerprintSettings,
    /// Where its checkpoints are: `<data_dir>/<id>`. `None` when neither the source nor the
    /// global options set a data directory.
    pub data_dir: Option<PathBuf>,
    /// Why Vector's read position for this source does not mean "delivered", or the agent cannot
    /// follow Vector's reading; empty when deletion may proceed. Filled by
    /// [`Topology::file_sources`] from the source's own settings and its sinks.
    pub deletion_blockers: Vec<String>,
}

impl FileSource {
    /// `max_line_bytes`: a longer line is discarded by Vector (ADR-0026 point 12.6).
    pub fn max_line_bytes(&self) -> usize {
        self.fingerprint.max_line_bytes
    }
}

impl Topology {
    /// Merge configuration files (name, JSON text). A component id that two files define, a file
    /// that is not a JSON object, or a component without a string `type` is an error.
    pub fn from_files<'a>(
        files: impl IntoIterator<Item = (&'a str, &'a str)>,
    ) -> Result<Self, String> {
        let mut topology = Topology::default();
        for (name, text) in files {
            let value: Value =
                serde_json::from_str(text).map_err(|error| format!("{name}: not JSON: {error}"))?;
            let Value::Object(object) = value else {
                return Err(format!("{name}: not a JSON object"));
            };
            topology.add(name, &object)?;
        }
        Ok(topology)
    }

    fn add(&mut self, name: &str, object: &Map<String, Value>) -> Result<(), String> {
        if let Some(data_dir) = object.get("data_dir") {
            let data_dir = data_dir
                .as_str()
                .ok_or_else(|| format!("{name}: data_dir is not a string"))?;
            if self.data_dir.is_some() {
                return Err(format!("{name}: data_dir is set by two files"));
            }
            self.data_dir = Some(PathBuf::from(data_dir));
        }
        for (section, kind) in [
            ("sources", Kind::Source),
            ("transforms", Kind::Transform),
            ("sinks", Kind::Sink),
        ] {
            let Some(table) = object.get(section) else {
                continue;
            };
            let table = table
                .as_object()
                .ok_or_else(|| format!("{name}: {section} is not a table"))?;
            for (id, component) in table {
                let component = component
                    .as_object()
                    .ok_or_else(|| format!("{name}: {section}.{id} is not a table"))?;
                let component_type = component
                    .get("type")
                    .and_then(Value::as_str)
                    .ok_or_else(|| format!("{name}: {section}.{id} has no type"))?
                    .to_string();
                let inputs = match component.get("inputs") {
                    None => Vec::new(),
                    Some(Value::Array(inputs)) => inputs
                        .iter()
                        .map(|input| {
                            input.as_str().map(str::to_string).ok_or_else(|| {
                                format!("{name}: {section}.{id}.inputs holds a non-string")
                            })
                        })
                        .collect::<Result<_, _>>()?,
                    Some(_) => return Err(format!("{name}: {section}.{id}.inputs is not a list")),
                };
                if self.components.contains_key(id) {
                    return Err(format!("{name}: component id '{id}' is defined twice"));
                }
                self.components.insert(
                    id.clone(),
                    Component {
                        id: id.clone(),
                        kind,
                        component_type,
                        inputs,
                        table: component.clone(),
                    },
                );
            }
        }
        Ok(())
    }

    /// Every `file` source, with what blocks deletion for it. Not those of containers
    /// ([`CONTAINER_FILES`]): Docker rotates and deletes its files, the agent never does.
    pub fn file_sources(&self) -> Vec<FileSource> {
        self.components
            .values()
            .filter(|component| {
                component.kind == Kind::Source
                    && component.component_type == "file"
                    && container_files_of(&component.id).is_none()
            })
            .map(|component| self.file_source(component))
            .collect()
    }

    fn file_source(&self, component: &Component) -> FileSource {
        let table = &component.table;
        let mut blockers = Vec::new();
        let strings = |key: &str, blockers: &mut Vec<String>| -> Vec<String> {
            match table.get(key) {
                None => Vec::new(),
                Some(Value::Array(items)) => items
                    .iter()
                    .filter_map(|item| match item.as_str() {
                        Some(text) => Some(text.to_string()),
                        None => {
                            blockers.push(format!("{key} holds a non-string"));
                            None
                        }
                    })
                    .collect(),
                Some(_) => {
                    blockers.push(format!("{key} is not a list"));
                    Vec::new()
                }
            }
        };
        let include = strings("include", &mut blockers);
        let exclude = strings("exclude", &mut blockers);
        let max_line_bytes = match table.get("max_line_bytes") {
            None => DEFAULT_MAX_LINE_BYTES,
            Some(value) => match value.as_u64().and_then(|n| usize::try_from(n).ok()) {
                Some(n) if n > 0 => n,
                _ => {
                    blockers.push("max_line_bytes is not a positive number".into());
                    DEFAULT_MAX_LINE_BYTES
                }
            },
        };
        let mut fingerprint = FingerprintSettings {
            max_line_bytes,
            ..FingerprintSettings::default()
        };
        match table.get("fingerprint") {
            None => {}
            Some(Value::Object(settings)) => {
                match settings.get("strategy").and_then(Value::as_str) {
                    None | Some("checksum") => {}
                    Some(other) => blockers.push(format!(
                        "fingerprint strategy '{other}' (only checksum is followed)"
                    )),
                }
                for (key, slot) in [
                    ("lines", &mut fingerprint.lines),
                    (
                        "ignored_header_bytes",
                        &mut fingerprint.ignored_header_bytes,
                    ),
                ] {
                    if let Some(value) = settings.get(key) {
                        match value.as_u64().and_then(|n| usize::try_from(n).ok()) {
                            Some(n) => *slot = n,
                            None => blockers.push(format!("fingerprint.{key} is not a number")),
                        }
                    }
                }
                for key in settings.keys() {
                    if !["strategy", "lines", "ignored_header_bytes"].contains(&key.as_str()) {
                        blockers.push(format!("unknown fingerprint setting '{key}'"));
                    }
                }
            }
            Some(_) => blockers.push("fingerprint is not a table".into()),
        }
        // Settings under which the read position moves past lines that were never delivered, or
        // the agent would scan or hash other bytes than Vector reads.
        if let Some(value) = table.get("read_from") {
            if value.as_str() != Some("beginning") {
                blockers.push(format!(
                    "read_from {value} (a new file is not read from its start)"
                ));
            }
        }
        if let Some(value) = table.get("start_at_beginning") {
            if value.as_bool() != Some(true) {
                blockers.push("start_at_beginning is not true".into());
            }
        }
        if let Some(value) = table.get("ignore_checkpoints") {
            if value.as_bool() != Some(false) {
                blockers.push("ignore_checkpoints is set".into());
            }
        }
        if table.contains_key("remove_after_secs") {
            blockers.push("remove_after_secs is set (Vector would delete files itself)".into());
        }
        if table.contains_key("encoding") {
            blockers.push("encoding is set (the agent scans raw bytes)".into());
        }
        if let Some(value) = table.get("line_delimiter") {
            if value.as_str() != Some("\n") {
                blockers.push("line_delimiter is not \\n".into());
            }
        }
        if include.is_empty() {
            blockers.push("no include pattern".into());
        }
        let data_dir = match table.get("data_dir") {
            Some(value) => match value.as_str() {
                Some(dir) => Some(PathBuf::from(dir)),
                None => {
                    blockers.push("data_dir is not a string".into());
                    None
                }
            },
            None => self.data_dir.clone(),
        };
        if data_dir.is_none() {
            blockers.push("no data_dir".into());
        }
        blockers.extend(self.sink_blockers(&component.id));
        FileSource {
            id: component.id.clone(),
            include,
            exclude,
            fingerprint,
            data_dir,
            deletion_blockers: blockers,
        }
    }

    /// The ids of the components that take `upstream`'s events as an input: an input names it,
    /// one of its named outputs (`route.class`), or matches it with a wildcard. A wildcard is taken
    /// to match whenever it could, which only adds components to check.
    fn consumers(&self, upstream: &str) -> Vec<&Component> {
        self.components
            .values()
            .filter(|component| {
                component.inputs.iter().any(|input| {
                    input == upstream
                        || input
                            .strip_prefix(upstream)
                            .is_some_and(|rest| rest.starts_with('.'))
                        || (input.contains('*')
                            && (wildcard(input, upstream)
                                || input
                                    .rsplit_once('.')
                                    .is_some_and(|(head, _)| wildcard(head, upstream))))
                })
            })
            .collect()
    }

    /// Why the sinks downstream of a source do not make its read position mean "delivered"
    /// (ADR-0026 point 7 and point 12.5). Every sink reached from the source is checked; a source
    /// that reaches no sink is blocked too (its events go nowhere, yet they are acknowledged).
    fn sink_blockers(&self, source: &str) -> Vec<String> {
        let mut blockers = Vec::new();
        let mut seen = BTreeSet::new();
        let mut queue = VecDeque::from([source.to_string()]);
        let mut sinks = 0;
        while let Some(id) = queue.pop_front() {
            for consumer in self.consumers(&id) {
                if !seen.insert(consumer.id.clone()) {
                    continue;
                }
                match consumer.kind {
                    Kind::Sink => {
                        sinks += 1;
                        if let Some(problem) = files_sink_problem(consumer) {
                            blockers.push(format!("sink '{}': {problem}", consumer.id));
                        }
                    }
                    Kind::Transform => queue.push_back(consumer.id.clone()),
                    Kind::Source => {}
                }
            }
        }
        if sinks == 0 {
            blockers.push("its events reach no sink".into());
        }
        blockers
    }
}

/// `None` when the sink is the files sink of ADR-0026 point 7, otherwise what differs.
fn files_sink_problem(sink: &Component) -> Option<String> {
    let table = &sink.table;
    if sink.component_type != "http" {
        return Some(format!("type '{}', not http", sink.component_type));
    }
    let acknowledged = match table.get("acknowledgements") {
        Some(Value::Bool(enabled)) => *enabled,
        Some(Value::Object(settings)) => {
            settings.get("enabled").and_then(Value::as_bool) == Some(true)
        }
        _ => false,
    };
    if !acknowledged {
        return Some("no end-to-end acknowledgements".into());
    }
    match table.get("buffer") {
        None => {}
        Some(Value::Object(buffer)) => {
            match buffer.get("type").and_then(Value::as_str) {
                None | Some("memory") => {}
                Some(other) => {
                    return Some(format!(
                        "a {other} buffer (the read position would move on the write into it)"
                    ))
                }
            }
            match buffer.get("when_full").and_then(Value::as_str) {
                None | Some("block") => {}
                Some(other) => return Some(format!("buffer.when_full '{other}', not block")),
            }
        }
        Some(_) => return Some("a buffer that is not one memory buffer".into()),
    }
    let retry_all = table
        .get("request")
        .and_then(|request| request.get("retry_strategy"))
        .or_else(|| table.get("retry_strategy"))
        .and_then(|strategy| strategy.get("type"))
        .and_then(Value::as_str)
        == Some("all");
    if !retry_all {
        return Some("retry_strategy is not {type: all} (a 4xx would drop lines)".into());
    }
    None
}

/// `*` matches any run of characters; nothing else is special.
fn wildcard(pattern: &str, text: &str) -> bool {
    let parts: Vec<&str> = pattern.split('*').collect();
    if parts.len() == 1 {
        return pattern == text;
    }
    let (first, last) = (parts[0], parts[parts.len() - 1]);
    if !text.starts_with(first) || text.len() < first.len() + last.len() || !text.ends_with(last) {
        return false;
    }
    let mut rest = &text[first.len()..text.len() - last.len()];
    for part in &parts[1..parts.len() - 1] {
        match rest.find(part) {
            Some(at) => rest = &rest[at + part.len()..],
            None => return false,
        }
    }
    true
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    fn files_sink() -> Value {
        json!({
            "type": "http",
            "inputs": ["route_app.short"],
            "uri": "https://store.example/insert/jsonline",
            "encoding": {"codec": "json"},
            "acknowledgements": {"enabled": true},
            "buffer": {"type": "memory", "max_events": 1000, "when_full": "block"},
            "retry_strategy": {"type": "all"}
        })
    }

    fn standard() -> Value {
        json!({
            "sources": {
                "app": {
                    "type": "file",
                    "include": ["/var/log/hsm/app/*.log"],
                    "max_line_bytes": 4194304
                }
            },
            "transforms": {
                "mask_app": {"type": "remap", "inputs": ["app"], "source": "."},
                "route_app": {
                    "type": "route",
                    "inputs": ["mask_app"],
                    "reroute_unmatched": false,
                    "route": {"short": "true"}
                }
            },
            "sinks": {"class_short": files_sink()}
        })
    }

    fn topology(files: &[Value]) -> Topology {
        let texts: Vec<String> = files.iter().map(Value::to_string).collect();
        Topology::from_files(
            texts
                .iter()
                .enumerate()
                .map(|(index, text)| (["base.json", "a.json", "b.json"][index], text.as_str())),
        )
        .expect("topology")
    }

    fn base() -> Value {
        json!({"data_dir": "/var/lib/hsm-vector/data", "api": {"enabled": false}})
    }

    #[test]
    fn the_standard_files_pipeline_allows_deletion() {
        let sources = topology(&[base(), standard()]).file_sources();
        assert_eq!(sources.len(), 1);
        let app = &sources[0];
        assert_eq!(app.id, "app");
        assert_eq!(app.include, vec!["/var/log/hsm/app/*.log"]);
        assert_eq!(
            app.data_dir,
            Some(PathBuf::from("/var/lib/hsm-vector/data"))
        );
        assert_eq!(app.max_line_bytes(), 4_194_304);
        assert_eq!(app.fingerprint.lines, 1);
        assert!(
            app.deletion_blockers.is_empty(),
            "{:?}",
            app.deletion_blockers
        );
    }

    #[test]
    fn the_fingerprint_follows_the_source() {
        let mut config = standard();
        config["sources"]["app"]["fingerprint"] =
            json!({"strategy": "checksum", "lines": 3, "ignored_header_bytes": 16});
        config["sources"]["app"]["data_dir"] = json!("/elsewhere");
        let app = &topology(&[base(), config]).file_sources()[0];
        assert_eq!(
            (app.fingerprint.lines, app.fingerprint.ignored_header_bytes),
            (3, 16)
        );
        assert_eq!(app.data_dir, Some(PathBuf::from("/elsewhere")));
        assert!(app.deletion_blockers.is_empty());
    }

    /// Condition 5 and the settings that make a read position mean something else: each one
    /// alone blocks deletion.
    #[test]
    fn every_unsafe_setting_blocks_deletion() {
        type Change = Box<dyn Fn(&mut Value)>;
        let cases: Vec<(&str, Change)> = vec![
            (
                "disk buffer",
                Box::new(|c| {
                    c["sinks"]["class_short"]["buffer"] =
                        json!({"type": "disk", "max_size": 268435488})
                }),
            ),
            (
                "drop when full",
                Box::new(|c| {
                    c["sinks"]["class_short"]["buffer"]["when_full"] = json!("drop_newest")
                }),
            ),
            (
                "two buffers",
                Box::new(|c| c["sinks"]["class_short"]["buffer"] = json!([{"type": "memory"}])),
            ),
            (
                "no acknowledgements",
                Box::new(|c| {
                    c["sinks"]["class_short"]
                        .as_object_mut()
                        .unwrap()
                        .remove("acknowledgements");
                }),
            ),
            (
                "acknowledgements off",
                Box::new(|c| c["sinks"]["class_short"]["acknowledgements"] = json!(false)),
            ),
            (
                "default retry",
                Box::new(|c| {
                    c["sinks"]["class_short"]
                        .as_object_mut()
                        .unwrap()
                        .remove("retry_strategy");
                }),
            ),
            (
                "retry transient",
                Box::new(|c| {
                    c["sinks"]["class_short"]["retry_strategy"] = json!({"type": "default"})
                }),
            ),
            (
                "blackhole sink",
                Box::new(|c| c["sinks"]["class_short"]["type"] = json!("blackhole")),
            ),
            (
                "a second sink",
                Box::new(|c| {
                    c["sinks"]["copy"] = json!({"type": "console", "inputs": ["mask_app"]})
                }),
            ),
            (
                "a wildcard sink",
                Box::new(|c| {
                    c["sinks"]["copy"] = json!({"type": "console", "inputs": ["route_*"]})
                }),
            ),
            (
                "no sink",
                Box::new(|c| {
                    c["sinks"].as_object_mut().unwrap().clear();
                }),
            ),
            (
                "device and inode",
                Box::new(|c| {
                    c["sources"]["app"]["fingerprint"] = json!({"strategy": "device_and_inode"})
                }),
            ),
            (
                "read from end",
                Box::new(|c| c["sources"]["app"]["read_from"] = json!("end")),
            ),
            (
                "start at end",
                Box::new(|c| c["sources"]["app"]["start_at_beginning"] = json!(false)),
            ),
            (
                "ignore checkpoints",
                Box::new(|c| c["sources"]["app"]["ignore_checkpoints"] = json!(true)),
            ),
            (
                "remove after",
                Box::new(|c| c["sources"]["app"]["remove_after_secs"] = json!(3600)),
            ),
            (
                "encoding",
                Box::new(|c| c["sources"]["app"]["encoding"] = json!({"charset": "utf-16le"})),
            ),
            (
                "other delimiter",
                Box::new(|c| c["sources"]["app"]["line_delimiter"] = json!("\r\n")),
            ),
            (
                "no include",
                Box::new(|c| c["sources"]["app"]["include"] = json!([])),
            ),
            (
                "bad line limit",
                Box::new(|c| c["sources"]["app"]["max_line_bytes"] = json!(0)),
            ),
            (
                "unknown fingerprint key",
                Box::new(|c| c["sources"]["app"]["fingerprint"] = json!({"bytes": 256})),
            ),
        ];
        for (name, change) in cases {
            let mut config = standard();
            change(&mut config);
            let app = &topology(&[base(), config]).file_sources()[0];
            assert!(
                !app.deletion_blockers.is_empty(),
                "{name}: deletion was not blocked"
            );
        }
        // Without a data directory anywhere there are no read positions to trust.
        let app = &topology(&[standard()]).file_sources()[0];
        assert!(app.deletion_blockers.iter().any(|b| b.contains("data_dir")));
    }

    #[test]
    fn retry_strategy_under_request_counts_too() {
        let mut config = standard();
        let sink = config["sinks"]["class_short"].as_object_mut().unwrap();
        sink.remove("retry_strategy");
        sink.insert("request".into(), json!({"retry_strategy": {"type": "all"}}));
        assert!(topology(&[base(), config]).file_sources()[0]
            .deletion_blockers
            .is_empty());
    }

    #[test]
    fn a_shared_sink_in_another_file_is_followed_through_a_wildcard() {
        let mut source = standard();
        source.as_object_mut().unwrap().remove("sinks");
        let mut sinks = json!({"sinks": {"class_short": files_sink()}});
        sinks["sinks"]["class_short"]["inputs"] = json!(["route_*.short"]);
        let app = &topology(&[base(), source, sinks]).file_sources()[0];
        assert!(
            app.deletion_blockers.is_empty(),
            "{:?}",
            app.deletion_blockers
        );
    }

    #[test]
    fn broken_files_are_refused() {
        for bad in [
            "[]",
            "not json",
            r#"{"sources": []}"#,
            r#"{"sources": {"a": {"include": []}}}"#,
            r#"{"sinks": {"a": {"type": "http", "inputs": "x"}}}"#,
        ] {
            assert!(Topology::from_files([("x.json", bad)]).is_err(), "{bad}");
        }
        let twice = r#"{"sources": {"a": {"type": "file", "include": ["/x"]}}}"#;
        assert!(Topology::from_files([("x.json", twice), ("y.json", twice)]).is_err());
        let data = r#"{"data_dir": "/a"}"#;
        assert!(Topology::from_files([("x.json", data), ("y.json", data)]).is_err());
    }

    #[test]
    fn wildcards_match_like_vector_inputs() {
        assert!(wildcard("route_*", "route_app"));
        assert!(wildcard("*", "anything"));
        assert!(wildcard("a*b*c", "aXbYc"));
        assert!(!wildcard("a*b*c", "aXbY"));
        assert!(!wildcard("route_*", "mask_app"));
        assert!(wildcard("exact", "exact"));
        assert!(!wildcard("ab*ba", "aba"));
    }
}
