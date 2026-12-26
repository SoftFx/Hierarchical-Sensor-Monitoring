//! The host configuration the server sends (epic #2034 step 3, #2038), checked on this side: the
//! golden file the server's tests write, `tests/contracts/product-logs/host-configuration.json`
//! at the repository root, goes through the helper's own parsing, schema, policy and pruning.
//! The server checks the same file against what it composes, so a change on either side that
//! the other does not follow fails a test. `HSM_HOST_CONFIGURATION_CONTRACT` names another copy.
//! A missing golden file fails the test: both sides are on one branch since step 3 merged.
//!
//! A Windows agent's golden (#2040, part W2), `host-configuration.windows.json`, goes through the
//! same steps with the Windows path flavor (`HSM_WINDOWS_HOST_CONFIGURATION_CONTRACT` names
//! another copy): the Linux CI checks it too.
//!
//! The same product's configuration as an agent of another product runs it beside its own (#2118
//! part 6b, `?as=additional`), `host-configuration.additional.json`, goes through the same steps,
//! alone and in one configuration with the own golden: every name of it is tagged with the
//! product, so the two share no file, component or secret.

#![cfg(feature = "helper")]

use std::collections::{BTreeMap, BTreeSet};
use std::path::PathBuf;

use hsm_linux_probe_logs::host_config::HostConfiguration;
use hsm_linux_probe_logs::platform::{PathFlavor, Platform};
use hsm_linux_probe_logs::policy::Policy;
use hsm_linux_probe_logs::prune;
use hsm_linux_probe_logs::schema::{self, FileSpec};
use hsm_linux_probe_logs::topology::Topology;
use serde_json::Value;

fn golden() -> (PathBuf, String) {
    golden_file("HSM_HOST_CONFIGURATION_CONTRACT", "host-configuration.json")
}

fn golden_file(variable: &str, name: &str) -> (PathBuf, String) {
    let path = std::env::var_os(variable)
        .map(PathBuf::from)
        .unwrap_or_else(|| {
            PathBuf::from(env!("CARGO_MANIFEST_DIR"))
                .join("../../../tests/contracts/product-logs")
                .join(name)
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

/// #2102: the golden is the answer to an agent that takes `knownSources`. The standard product has
/// sources of the other platform, so the list is not empty, and no source the files run is in it.
fn known_sources_are_the_sources_not_run(configuration: &HostConfiguration) {
    known_sources_not_run(configuration, "src-");
}

/// As [`known_sources_are_the_sources_not_run`], every known source starting with `prefix`.
fn known_sources_not_run(configuration: &HostConfiguration, prefix: &str) {
    let known = configuration
        .known_sources
        .as_ref()
        .expect("the golden names the known sources");
    assert!(!known.is_empty());
    let run: BTreeSet<&str> = configuration
        .files
        .iter()
        .flat_map(|file| {
            file.spec["sources"]
                .as_object()
                .into_iter()
                .flatten()
                .map(|(id, _)| id.as_str())
        })
        .collect();
    assert!(!run.is_empty());
    for id in known {
        assert!(id.starts_with(prefix), "{id}");
        assert!(!run.contains(id.as_str()), "{id} is run and known");
    }
}

#[test]
fn the_servers_host_configuration_is_what_the_helper_takes() {
    let (path, text) = golden();
    eprintln!("golden file: {}", path.display());
    let configuration = HostConfiguration::parse(&text).expect("the envelope parses");
    configuration.check().expect("the envelope checks");
    assert!(!configuration.files.is_empty());
    known_sources_are_the_sources_not_run(&configuration);
    the_helper_takes(&configuration);
}

/// #2118 (server 3.46.19, agent 0.18.18): a product whose modules read containers through its
/// type's container categories, `host-configuration.module-containers.json`: one `docker_logs`
/// source per module, with the container names, the category's start pattern and what the product
/// lists (`module`), its stamp and the category's parsing chain, and an administrator's source
/// `shop` that leaves out what the modules read (`leaveOut`), is taken as every other file. After
/// the claims (`claims::decide`, one product) the source `shop` itself drops the
/// modules' containers. Vector is given files only (#2208).
#[test]
fn the_servers_module_containers_configuration_is_what_the_helper_takes() {
    let (path, text) = golden_file(
        "HSM_MODULE_CONTAINERS_HOST_CONFIGURATION_CONTRACT",
        "host-configuration.module-containers.json",
    );
    eprintln!("golden file: {}", path.display());
    let configuration = HostConfiguration::parse(&text).expect("the envelope parses");
    configuration.check().expect("the envelope checks");
    known_sources_are_the_sources_not_run(&configuration);
    let module_containers: Vec<&str> = configuration
        .files
        .iter()
        .filter(|file| file.name.starts_with("source-container-"))
        .map(|file| file.name.as_str())
        .collect();
    assert_eq!(module_containers.len(), 3, "{module_containers:?}");
    for file in configuration
        .files
        .iter()
        .filter(|file| file.name.starts_with("source-container-"))
    {
        for (_, source) in file.spec["sources"].as_object().into_iter().flatten() {
            assert_eq!(source["type"], "docker_logs", "{}", file.name);
        }
    }
    the_helper_takes_with(&configuration, &["gateway-", "shop-"]);

    let mut decided = configuration.clone();
    hsm_linux_probe_logs::claims::decide(&mut decided.files, &Default::default());
    let shop = decided
        .files
        .iter()
        .find_map(|file| file.spec["sources"].get("src-shop"))
        .expect("the administrator's source");
    let left_out = |prefix: bool| -> Vec<&str> {
        let entries = shop["leftOut"].as_array().unwrap().iter();
        entries
            .map(|left| &left["container"])
            .filter(|name| name["prefix"] == prefix)
            .map(|name| name["name"].as_str().unwrap())
            .collect()
    };
    assert_eq!(left_out(true), ["shop-job-", "shop-worker-"]);
    assert_eq!(left_out(false), ["shop-api", "shop-cron"]);
    the_helper_takes_with(&decided, &["gateway-", "shop-"]);
    let policy = Policy::parse(
        r#"{"sinkHosts": ["logs.example.com"], "containers": ["gateway-", "shop-"]}"#,
    )
    .unwrap();
    let render = |source: &str| -> Value {
        let file = decided
            .files
            .iter()
            .find(|file| file.spec["sources"].get(source).is_some())
            .unwrap();
        serde_json::from_str(&schema::render(&file.spec, &policy).unwrap()).unwrap()
    };
    let shop = render("src-shop");
    let source = shop["transforms"]["src-shop"]["source"].as_str().unwrap();
    for test in [
        "hsm_c == \"shop-api\"",
        "hsm_c == \"shop-cron\"",
        "starts_with(hsm_c, \"shop-job-\")",
        "starts_with(hsm_c, \"shop-worker-\")",
    ] {
        assert!(source.contains(test), "{test}: {source}");
    }
    let api = render("src-container-api-out-8ea92975");
    assert!(api["transforms"]["src-container-api-out-8ea92975__lines"].is_object());
    assert_eq!(api["sources"].as_object().unwrap().len(), 1);
    assert_eq!(
        api["sources"]["src-container-api-out-8ea92975__files"]["type"],
        "file"
    );
}

/// The tag of the standard product's additional answer: `p` and the first 8 hex digits of its id.
const STANDARD_TAG: &str = "p2038a1d4";

/// #2118 part 6b: the standard product's additional answer is taken as the own one is, every name
/// of it tagged.
#[test]
fn the_servers_additional_host_configuration_is_what_the_helper_takes() {
    let (path, text) = golden_file(
        "HSM_ADDITIONAL_HOST_CONFIGURATION_CONTRACT",
        "host-configuration.additional.json",
    );
    eprintln!("golden file: {}", path.display());
    let configuration = HostConfiguration::parse(&text).expect("the envelope parses");
    configuration.check().expect("the envelope checks");
    assert!(!configuration.files.is_empty());
    known_sources_not_run(&configuration, &format!("{STANDARD_TAG}-src-"));
    let tagged = format!("{STANDARD_TAG}-");
    for file in &configuration.files {
        assert!(file.name.starts_with(&tagged), "{}", file.name);
        for id in component_ids(&file.spec) {
            assert!(id.starts_with(&tagged), "{}: {id}", file.name);
        }
    }
    for key in configuration.secrets.0.keys() {
        assert!(key.starts_with(&format!("{STANDARD_TAG}.")), "{key}");
    }
    the_helper_takes(&configuration);
}

/// #2118 part 6b: the own golden and the additional one in one configuration, as an agent that
/// runs another product beside its own holds them: no file, component id, known source or secret
/// is given twice, and the helper takes the whole set as it takes each.
#[test]
fn the_own_and_the_additional_host_configurations_are_taken_together() {
    let own = HostConfiguration::parse(&golden().1).expect("the own golden parses");
    let additional = HostConfiguration::parse(
        &golden_file(
            "HSM_ADDITIONAL_HOST_CONFIGURATION_CONTRACT",
            "host-configuration.additional.json",
        )
        .1,
    )
    .expect("the additional golden parses");

    let ids = |configuration: &HostConfiguration| -> BTreeSet<String> {
        configuration
            .files
            .iter()
            .flat_map(|file| component_ids(&file.spec))
            .collect()
    };
    assert!(ids(&own).is_disjoint(&ids(&additional)));
    let secrets = |configuration: &HostConfiguration| -> BTreeSet<String> {
        configuration.secrets.0.keys().cloned().collect()
    };
    assert!(secrets(&own).is_disjoint(&secrets(&additional)));
    let known = |configuration: &HostConfiguration| configuration.known_sources.clone().unwrap();
    assert!(known(&own).is_disjoint(&known(&additional)));

    let mut together = own.clone();
    together.files.extend(additional.files.iter().cloned());
    together.secrets.0.extend(
        additional
            .secrets
            .0
            .iter()
            .map(|(k, v)| (k.clone(), v.clone())),
    );
    together.known_sources = Some(known(&own).union(&known(&additional)).cloned().collect());
    together
        .check()
        .expect("one configuration: no file is given twice");
    let all: Vec<String> = together
        .files
        .iter()
        .flat_map(|file| component_ids(&file.spec))
        .collect();
    assert_eq!(
        all.len(),
        all.iter().collect::<BTreeSet<_>>().len(),
        "no component id is given twice"
    );
    the_helper_takes(&together);
}

/// Every component id of a spec.
fn component_ids(spec: &Value) -> Vec<String> {
    ["sources", "transforms", "sinks"]
        .into_iter()
        .flat_map(|section| {
            spec[section]
                .as_object()
                .into_iter()
                .flatten()
                .map(|(id, _)| id.clone())
                .collect::<Vec<_>>()
        })
        .collect()
}

/// A Linux configuration through the helper's schema, policy, pruning and topology.
fn the_helper_takes(configuration: &HostConfiguration) {
    // The prefix the server's composer uses for the gateway's containers.
    the_helper_takes_with(configuration, &["gateway-"]);
}

/// As [`the_helper_takes`], under a policy that allows the container name prefixes given.
fn the_helper_takes_with(configuration: &HostConfiguration, allowed_containers: &[&str]) {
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
            "containers": allowed_containers,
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
        containers.iter().all(|name| allowed_containers
            .iter()
            .any(|prefix| name.starts_with(prefix))),
        "the golden file reads containers outside the policy's prefixes: {containers:?}"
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

/// The Windows agent's golden: every file in its schema with the Windows flavor, every file
/// rendered under a policy that allows what it reads (its roots, `convention` resolved to the
/// agent's `%ProgramData%\HSM\logs`) and its Event Log channels, nothing pruned, and every file
/// source's patterns absolute under its root.
#[test]
fn the_servers_windows_host_configuration_is_what_the_windows_agent_takes() {
    let (path, text) = golden_file(
        "HSM_WINDOWS_HOST_CONFIGURATION_CONTRACT",
        "host-configuration.windows.json",
    );
    eprintln!("golden file: {}", path.display());
    let platform = Platform::windows(r"C:\ProgramData").unwrap();
    let configuration = HostConfiguration::parse(&text).expect("the envelope parses");
    configuration.check().expect("the envelope checks");
    assert!(!configuration.files.is_empty());
    known_sources_are_the_sources_not_run(&configuration);

    let mut read_roots: BTreeSet<String> =
        BTreeSet::from([platform.conventional_root.display().to_string()]);
    let mut channels = BTreeSet::new();
    let mut file_sources = 0;
    let mut event_sources = 0;
    for file in &configuration.files {
        FileSpec::parse_for(&file.spec, PathFlavor::Windows)
            .unwrap_or_else(|error| panic!("{}: {error}", file.name));
        for source in file.spec["sources"]
            .as_object()
            .into_iter()
            .flatten()
            .map(|(_, s)| s)
        {
            match source["type"].as_str() {
                Some("file") => {
                    file_sources += 1;
                    let root = source["root"]
                        .as_str()
                        .expect("a Windows file source has a root");
                    if root != schema::CONVENTION_ROOT {
                        read_roots.insert(root.to_string());
                    }
                }
                Some("windows_event_log") => {
                    event_sources += 1;
                    for channel in source["channels"].as_array().into_iter().flatten() {
                        channels.insert(channel.as_str().unwrap().to_string());
                    }
                }
                other => panic!("{}: a Windows agent has no {other:?} source", file.name),
            }
        }
    }
    assert!(
        file_sources > 0 && event_sources > 0,
        "the golden covers both source types"
    );
    let policy = Policy::parse_for(
        &serde_json::json!({
            "sinkHosts": ["logs.example.com"],
            "readRoots": read_roots,
            "eventLogChannels": channels,
        })
        .to_string(),
        platform.clone(),
    )
    .unwrap();

    let mut rendered = BTreeMap::new();
    for file in &configuration.files {
        let text = schema::render(&file.spec, &policy)
            .unwrap_or_else(|reason| panic!("{} refused: {reason}", file.name));
        schema::check_rendered(&text, &policy)
            .unwrap_or_else(|error| panic!("{}: {error}", file.name));
        rendered.insert(file.name.clone(), text);
    }
    assert_eq!(rendered.len(), configuration.files.len());
    eprintln!(
        "rendered {} of {} files: {:?}",
        rendered.len(),
        configuration.files.len(),
        rendered.keys().collect::<Vec<_>>()
    );

    // What Vector reads: absolute drive-letter patterns under the policy's roots.
    for (name, text) in &rendered {
        let value: Value = serde_json::from_str(text).unwrap();
        for (id, source) in value["sources"].as_object().into_iter().flatten() {
            for pattern in source["include"].as_array().into_iter().flatten() {
                let pattern = pattern.as_str().unwrap();
                assert!(
                    pattern.starts_with(r"C:\"),
                    "{name}: {id} reads {pattern}, not an absolute Windows pattern"
                );
                eprintln!("{name}: {id} reads {pattern}");
            }
            if source["type"] == "windows_event_log" {
                assert_eq!(source["read_existing_events"], false, "{name}: {id}");
            }
        }
    }

    // Nothing is pruned: every input names a component of the set.
    let pruned = prune::prune(&rendered);
    assert!(
        pruned.notes.is_empty() && pruned.emptied.is_empty(),
        "{pruned:#?}"
    );

    // The Linux agent takes none of the Windows sources.
    let linux = Policy::parse(r#"{"sinkHosts": ["logs.example.com"]}"#).unwrap();
    for file in &configuration.files {
        let windows_sources = file.spec["sources"]
            .as_object()
            .is_some_and(|sources| !sources.is_empty());
        if windows_sources {
            assert!(
                schema::render(&file.spec, &linux).is_err(),
                "{}: a Linux agent took a Windows source",
                file.name
            );
        }
    }

    // What the deletion rule makes of it (reported, not asserted: it is the server's design).
    let mut set: Vec<(&str, &str)> = vec![(
        "00-base.json",
        r#"{"data_dir": "C:\\ProgramData\\HSM\\vector\\data"}"#,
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
