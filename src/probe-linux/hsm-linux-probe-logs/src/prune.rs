//! Keep one refused source from stopping every other: inputs that name nothing in effect are
//! taken out before `vector validate` sees the set.
//!
//! The server sends one file per source and one shared pipeline file whose first transforms read
//! every source's output. When the helper refuses a source's file (outside the policy, or Vector
//! refuses it) or the server sends a pipeline input nobody defines, the pipeline would not validate
//! and nothing would be shipped. [`prune`] removes such inputs across the whole set; a transform
//! or sink left with no input goes too, and so on until nothing changes. What it removed is
//! reported per file. A file left with no component at all is for the caller to refuse.
//!
//! The outputs a component offers: its id; for a `route`, `<id>.<route>` for each route and
//! `<id>._unmatched` when `reroute_unmatched` is not false; for a `remap` with
//! `reroute_dropped: true`, `<id>.dropped`.

use std::collections::{BTreeMap, BTreeSet};

use serde_json::{Map, Value};

/// The result of [`prune`].
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct Pruned {
    /// The files, changed where something was removed (texts of the unchanged ones as given).
    pub files: BTreeMap<String, String>,
    /// File -> what was removed from it.
    pub notes: BTreeMap<String, Vec<String>>,
    /// Files that were left with no component.
    pub emptied: BTreeSet<String>,
}

const SECTIONS: [&str; 3] = ["sources", "transforms", "sinks"];

fn outputs(id: &str, component: &Value, defined: &mut BTreeSet<String>) {
    defined.insert(id.to_string());
    match component.get("type").and_then(Value::as_str) {
        Some("route") => {
            if let Some(routes) = component.get("route").and_then(Value::as_object) {
                for name in routes.keys() {
                    defined.insert(format!("{id}.{name}"));
                }
            }
            if component.get("reroute_unmatched").and_then(Value::as_bool) != Some(false) {
                defined.insert(format!("{id}._unmatched"));
            }
        }
        Some("remap")
            if component.get("reroute_dropped").and_then(Value::as_bool) == Some(true) =>
        {
            defined.insert(format!("{id}.dropped"));
        }
        _ => {}
    }
}

/// How the note of an input taken out ends, after the component that read it.
pub fn no_longer_reads(input: &str) -> String {
    format!(" no longer reads '{input}' (not in effect)")
}

/// Remove, across `files` (name -> Vector JSON), every input no component of the set offers, and
/// every transform or sink then left without inputs. A text that does not parse is left alone.
pub fn prune(files: &BTreeMap<String, String>) -> Pruned {
    let mut parsed: BTreeMap<String, Map<String, Value>> = files
        .iter()
        .filter_map(|(name, text)| {
            let value: Value = serde_json::from_str(text).ok()?;
            value
                .as_object()
                .cloned()
                .map(|object| (name.clone(), object))
        })
        .collect();
    let mut notes: BTreeMap<String, Vec<String>> = BTreeMap::new();
    loop {
        let mut defined = BTreeSet::new();
        for object in parsed.values() {
            for section in SECTIONS {
                for (id, component) in object
                    .get(section)
                    .and_then(Value::as_object)
                    .into_iter()
                    .flatten()
                {
                    outputs(id, component, &mut defined);
                }
            }
        }
        let mut changed = false;
        for (name, object) in &mut parsed {
            for section in ["transforms", "sinks"] {
                let Some(table) = object.get_mut(section).and_then(Value::as_object_mut) else {
                    continue;
                };
                let mut gone = Vec::new();
                for (id, component) in table.iter_mut() {
                    let Some(inputs) = component.get_mut("inputs").and_then(Value::as_array_mut)
                    else {
                        continue;
                    };
                    let before = inputs.len();
                    let mut missing = Vec::new();
                    inputs.retain(|input| {
                        let keep = input.as_str().is_some_and(|input| defined.contains(input));
                        if !keep {
                            missing.push(input.as_str().unwrap_or("?").to_string());
                        }
                        keep
                    });
                    if inputs.len() == before {
                        continue;
                    }
                    changed = true;
                    let list = notes.entry(name.clone()).or_default();
                    for input in missing {
                        list.push(format!("'{id}'{}", no_longer_reads(&input)));
                    }
                    if inputs.is_empty() {
                        gone.push(id.clone());
                    }
                }
                for id in gone {
                    table.remove(&id);
                    notes
                        .entry(name.clone())
                        .or_default()
                        .push(format!("'{id}' dropped: none of its inputs is in effect"));
                }
                if table.is_empty() {
                    object.remove(section);
                }
            }
        }
        if !changed {
            break;
        }
    }
    let mut pruned = Pruned {
        files: files.clone(),
        ..Pruned::default()
    };
    for (name, list) in notes {
        let Some(object) = parsed.get(&name) else {
            continue;
        };
        if SECTIONS
            .iter()
            .all(|section| !object.contains_key(*section))
        {
            pruned.emptied.insert(name.clone());
        }
        let mut text =
            serde_json::to_string_pretty(&Value::Object(object.clone())).unwrap_or_default();
        text.push('\n');
        pruned.files.insert(name.clone(), text);
        pruned.notes.insert(name, list);
    }
    pruned
}

fn components(text: &str) -> BTreeMap<String, Value> {
    let Ok(Value::Object(object)) = serde_json::from_str::<Value>(text) else {
        return BTreeMap::new();
    };
    SECTIONS
        .iter()
        .filter_map(|section| object.get(*section).and_then(Value::as_object))
        .flat_map(|table| {
            table
                .iter()
                .map(|(id, component)| (id.clone(), component.clone()))
        })
        .collect()
}

/// Whether a component of `reader` (Vector JSON) takes an input from a component `writer`
/// defines (`<id>` or `<id>.<output>`).
pub fn reads_from(reader: &str, writer: &str) -> bool {
    let written = components(writer);
    components(reader).values().any(|component| {
        component
            .get("inputs")
            .and_then(Value::as_array)
            .into_iter()
            .flatten()
            .filter_map(Value::as_str)
            .any(|input| written.contains_key(input.split('.').next().unwrap_or(input)))
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    fn set(files: &[(&str, Value)]) -> BTreeMap<String, String> {
        files
            .iter()
            .map(|(name, value)| ((*name).to_string(), value.to_string()))
            .collect()
    }

    fn parsed(pruned: &Pruned, name: &str) -> Value {
        serde_json::from_str(&pruned.files[name]).unwrap()
    }

    fn pipeline() -> Value {
        json!({
            "transforms": {
                "mask": {"type": "remap", "inputs": ["stamp-a", "stamp-b"], "source": ".",
                         "drop_on_error": true, "reroute_dropped": true},
                "mask_failed": {"type": "remap", "inputs": ["mask.dropped"], "source": "."},
                "class": {"type": "route", "inputs": ["mask", "mask_failed"],
                          "route": {"short": "true"}, "reroute_unmatched": false}
            },
            "sinks": {"store": {"type": "http", "inputs": ["class.short"]}}
        })
    }

    fn source(name: &str) -> Value {
        json!({
            "sources": {format!("src-{name}"): {"type": "file", "include": ["/var/log/hsm/x/*"]}},
            "transforms": {format!("stamp-{name}"): {"type": "remap", "inputs": [format!("src-{name}")], "source": "."}}
        })
    }

    /// Everything defined: nothing changes, `<remap>.dropped` and `<route>.<output>` included.
    #[test]
    fn a_complete_set_is_left_as_it_is() {
        let files = set(&[
            ("pipeline.json", pipeline()),
            ("a.json", source("a")),
            ("b.json", source("b")),
        ]);
        let pruned = prune(&files);
        assert_eq!(pruned.files, files);
        assert!(pruned.notes.is_empty() && pruned.emptied.is_empty());
    }

    /// One source refused (its file absent): the pipeline reads the other one and goes on.
    #[test]
    fn a_refused_source_is_taken_out_of_the_pipeline_only() {
        let files = set(&[("pipeline.json", pipeline()), ("a.json", source("a"))]);
        let pruned = prune(&files);
        let pipeline = parsed(&pruned, "pipeline.json");
        assert_eq!(pipeline["transforms"]["mask"]["inputs"], json!(["stamp-a"]));
        assert_eq!(pipeline["sinks"]["store"]["inputs"], json!(["class.short"]));
        assert_eq!(pruned.files["a.json"], files["a.json"]);
        assert_eq!(
            pruned.notes["pipeline.json"],
            vec!["'mask' no longer reads 'stamp-b' (not in effect)"]
        );
        assert!(pruned.emptied.is_empty());
    }

    /// No source at all: the whole chain goes, link by link, and the file is left empty.
    #[test]
    fn a_chain_without_any_input_goes_entirely() {
        let pruned = prune(&set(&[("pipeline.json", pipeline())]));
        assert_eq!(parsed(&pruned, "pipeline.json"), json!({}));
        assert!(pruned.emptied.contains("pipeline.json"));
        let notes = &pruned.notes["pipeline.json"];
        for id in ["mask", "mask_failed", "class", "store"] {
            assert!(
                notes.iter().any(|note| note == &format!("'{id}' dropped: none of its inputs is in effect")),
                "{notes:?}"
            );
        }
    }

    /// The pipeline reads from a source file (through `<id>` and `<id>.<output>`); a source file
    /// reads from nothing the pipeline defines.
    #[test]
    fn reads_from_follows_inputs_to_the_defining_file() {
        let pipeline = pipeline().to_string();
        let a = source("a").to_string();
        assert!(reads_from(&pipeline, &a));
        assert!(!reads_from(&a, &pipeline));
        assert!(reads_from(&pipeline, &pipeline));
        let failed =
            json!({"sinks": {"x": {"type": "http", "inputs": ["mask.dropped"]}}}).to_string();
        assert!(reads_from(&failed, &pipeline));
        assert!(!reads_from(&failed, &a));
    }

    /// `.dropped` exists only with `reroute_dropped: true`, a route output only when the route
    /// names it, `_unmatched` only when it is not turned off.
    #[test]
    fn outputs_are_those_vector_offers() {
        let mut pipeline = pipeline();
        pipeline["transforms"]["mask"]["reroute_dropped"] = json!(false);
        pipeline["sinks"]["other"] =
            json!({"type": "http", "inputs": ["class.long", "class._unmatched", "class.short"]});
        let pruned = prune(&set(&[
            ("pipeline.json", pipeline),
            ("a.json", source("a")),
        ]));
        let pipeline = parsed(&pruned, "pipeline.json");
        assert_eq!(pipeline["transforms"]["class"]["inputs"], json!(["mask"]));
        assert!(pipeline["transforms"].get("mask_failed").is_none());
        assert_eq!(pipeline["sinks"]["other"]["inputs"], json!(["class.short"]));
    }
}
