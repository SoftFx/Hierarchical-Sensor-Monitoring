//! The host configuration the server sends (epic #2034 step 3, #2038), checked on this side: the
//! golden file the server's tests write, `tests/contracts/product-logs/host-configuration.json`
//! at the repository root, goes through the helper's own parsing, schema, policy and pruning.
//! The server checks the same file against what it composes, so a change on either side that
//! the other does not follow fails a test. `HSM_HOST_CONFIGURATION_CONTRACT` names another copy.
//! A missing golden file fails the test: both sides are on one branch since step 3 merged.

#![cfg(feature = "helper")]

use std::collections::{BTreeMap, BTreeSet};
use std::path::PathBuf;

use hsm_linux_probe_logs::host_config::HostConfiguration;
use hsm_linux_probe_logs::policy::Policy;
use hsm_linux_probe_logs::prune;
use hsm_linux_probe_logs::schema::{self, FileSpec};
use hsm_linux_probe_logs::topology::Topology;
use serde_json::Value;

fn golden() -> (PathBuf, String) {
    let path = std::env::var_os("HSM_HOST_CONFIGURATION_CONTRACT")
        .map(PathBuf::from)
        .unwrap_or_else(|| {
            PathBuf::from(env!("CARGO_MANIFEST_DIR"))
                .join("../../../tests/contracts/product-logs/host-configuration.json")
        });
    match std::fs::read_to_string(&path) {
        Ok(text) => (path, text),
        Err(error) => panic!(
            "no golden host configuration at {} ({error}): the server's tests write it (#2038)",
            path.display()
        ),
    }
}

/// A docker_logs source with no container filter, which the helper refuses (point 3 of the
/// security review: Vector would read every container on the host).
fn unfiltered_containers(spec: &Value) -> bool {
    spec["sources"]
        .as_object()
        .into_iter()
        .flatten()
        .any(|(_, source)| {
            source["type"] == "docker_logs"
                && source["includeContainers"]
                    .as_array()
                    .is_none_or(|names| names.is_empty())
        })
}

#[test]
fn the_servers_host_configuration_is_what_the_helper_takes() {
    let (path, text) = golden();
    eprintln!("golden file: {}", path.display());
    let configuration = HostConfiguration::parse(&text).expect("the envelope parses");
    configuration.check().expect("the envelope checks");
    assert!(!configuration.files.is_empty());

    // Every file is inside the schema, whatever the policy.
    for file in &configuration.files {
        FileSpec::parse(&file.spec).unwrap_or_else(|error| panic!("{}: {error}", file.name));
    }

    // Under a policy that allows what it reads and where it ships, every file renders, except a
    // container source without filters.
    let mut read_roots: BTreeSet<String> = BTreeSet::from(["/var/log/hsm".to_string()]);
    let mut units = BTreeSet::new();
    let mut containers = BTreeSet::new();
    for file in &configuration.files {
        for source in file.spec["sources"]
            .as_object()
            .into_iter()
            .flatten()
            .map(|(_, s)| s)
        {
            for pattern in source["include"].as_array().into_iter().flatten() {
                let pattern = pattern.as_str().unwrap();
                let folder: Vec<&str> = pattern
                    .split('/')
                    .take_while(|part| !part.contains(['*', '?', '[', '{']))
                    .collect();
                read_roots.insert(folder.join("/"));
            }
            for unit in source["includeUnits"].as_array().into_iter().flatten() {
                units.insert(unit.as_str().unwrap().to_string());
            }
            for name in source["includeContainers"].as_array().into_iter().flatten() {
                containers.insert(name.as_str().unwrap().to_string());
            }
        }
    }
    let policy = Policy::parse(
        &serde_json::json!({
            "sinkHosts": ["logs.example.com"],
            "readRoots": read_roots,
            "journaldUnits": units,
            // The prefix the server's composer uses for the gateway's containers.
            "containers": ["gateway-"],
        })
        .to_string(),
    )
    .unwrap();
    let mut rendered = BTreeMap::new();
    let mut refused = BTreeSet::new();
    for file in &configuration.files {
        match schema::render(&file.spec, &policy) {
            Ok(text) => {
                schema::check_rendered(&text, &policy)
                    .unwrap_or_else(|error| panic!("{}: {error}", file.name));
                rendered.insert(file.name.clone(), text);
            }
            Err(reason) => {
                assert!(
                    unfiltered_containers(&file.spec) && reason.contains("includeContainers"),
                    "{} refused: {reason}",
                    file.name
                );
                eprintln!(
                    "refused, as expected of an unfiltered container source: {} ({reason})",
                    file.name
                );
                refused.insert(file.name.clone());
            }
        }
    }

    // The right reason to pass: the helper takes every file but an unfiltered container source.
    let expected_refused: BTreeSet<String> = configuration
        .files
        .iter()
        .filter(|file| unfiltered_containers(&file.spec))
        .map(|file| file.name.clone())
        .collect();
    assert_eq!(refused, expected_refused);
    assert!(
        containers.iter().all(|name| name.starts_with("gateway-")),
        "the golden file reads containers outside the policy's prefix: {containers:?}"
    );
    eprintln!(
        "rendered {} of {} files: {:?}",
        rendered.len(),
        configuration.files.len(),
        rendered.keys().collect::<Vec<_>>()
    );

    // The shared pipeline loses only what read the refused files, and nothing else goes.
    let refused_ids: BTreeSet<String> = configuration
        .files
        .iter()
        .filter(|file| refused.contains(&file.name))
        .flat_map(|file| {
            ["sources", "transforms"].into_iter().flat_map(|section| {
                file.spec[section]
                    .as_object()
                    .into_iter()
                    .flatten()
                    .map(|(id, _)| id.clone())
                    .collect::<Vec<_>>()
            })
        })
        .collect();
    let pruned = prune::prune(&rendered);
    assert!(pruned.emptied.is_empty(), "{pruned:#?}");
    for (name, notes) in &pruned.notes {
        for note in notes {
            // A component that read a refused file stops reading it, and one left with no
            // input at all is dropped; nothing goes while every file renders.
            let reads_refused = note.contains("no longer reads")
                && refused_ids
                    .iter()
                    .any(|id| note.contains(&format!("'{id}'")));
            let dropped =
                !refused.is_empty() && note.ends_with("dropped: none of its inputs is in effect");
            assert!(reads_refused || dropped, "{name}: {note}");
            eprintln!("pruned: {name}: {note}");
        }
    }
    let complete = prune::prune(&pruned.files);
    assert!(
        complete.notes.is_empty(),
        "pruning again changes nothing: {complete:#?}"
    );

    // What the deletion rule makes of it (reported, not asserted: it is the server's design).
    let mut set: Vec<(&str, &str)> = vec![(
        "00-base.json",
        r#"{"data_dir": "/var/lib/hsm-vector/data"}"#,
    )];
    set.extend(
        pruned
            .files
            .iter()
            .map(|(name, text)| (name.as_str(), text.as_str())),
    );
    let topology = Topology::from_files(set).unwrap();
    for source in topology.file_sources() {
        eprintln!(
            "file source {}: deletion blockers {:?}",
            source.id, source.deletion_blockers
        );
    }
}
