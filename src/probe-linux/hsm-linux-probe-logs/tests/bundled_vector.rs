//! ADR-0026 point 13: the agent's fingerprint and checkpoint reader against the Vector it ships.
//!
//! Runs the real Vector binary named by `HSM_VECTOR_BIN` over a set of files that covers every
//! fingerprint rule ([`hsm_linux_probe_logs::fingerprint`]): plain and CRLF lines, two files with
//! the same first line, files that are too short to have a fingerprint, `fingerprint.lines: 2`,
//! `ignored_header_bytes`, and a first line longer than `max_line_bytes`. Once Vector has read
//! everything, every checkpoint it wrote must be one the agent predicts, at the file's size.
//!
//! The same binary reads a module's file with a start pattern (#2118, part 3), rendered by the
//! agent's own `schema::render`: a stack trace arrives as one event.
//!
//! The same code reads the checkpoints on both agents, so the test runs on both systems against
//! each one's pinned Vector (`src/vector/vector.pin`). `#[ignore]`d because it needs that binary:
//!
//! * Linux: `packaging/build-deb.sh` runs it against the binary it packages
//!   (`cargo test -p hsm-linux-probe-logs -- --include-ignored`), so a package whose Vector the
//!   agent does not understand is never built.
//! * Windows: `agent-windows-build.yml` and `agent-release.yml` run it against the `vector.exe`
//!   that `src/agent/packaging/fetch-vector.ps1` fetches, so an agent release whose Vector the
//!   agent does not understand is never published.
//!
//! Run by hand:
//!
//! ```bash
//! HSM_VECTOR_BIN=/path/to/vector cargo test -p hsm-linux-probe-logs --test bundled_vector -- --include-ignored
//! ```

#![cfg(any(target_os = "linux", windows))]

use std::collections::BTreeMap;
use std::fs;
use std::path::{Path, PathBuf};
use std::process::{Child, Command, Stdio};
use std::thread;
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

use hsm_linux_probe_logs::checkpoints::CheckpointIndex;
use hsm_linux_probe_logs::fingerprint::{
    fingerprint_file, Fingerprint, FingerprintSettings, DEFAULT_MAX_LINE_BYTES,
};
use serde_json::json;

/// Vector must have read every file within this time.
const DEADLINE: Duration = Duration::from_secs(60);

/// One file source of the test configuration.
struct Source {
    id: &'static str,
    folder: &'static str,
    settings: FingerprintSettings,
    /// (file name, content)
    files: Vec<(&'static str, Vec<u8>)>,
}

fn sources() -> Vec<Source> {
    let long_first_line = {
        let mut line = vec![b'x'; 200];
        line.extend_from_slice(b"\nsecond line\n");
        line
    };
    vec![
        Source {
            id: "files_default",
            folder: "default",
            settings: FingerprintSettings::default(),
            files: vec![
                ("plain.log", b"plain first line\nsecond\nthird\n".to_vec()),
                ("crlf.log", b"crlf first line\r\nsecond\r\n".to_vec()),
                // The same first line: Vector reads one of them and keeps one position.
                ("dup_a.log", b"same banner\nA1\n".to_vec()),
                ("dup_b.log", b"same banner\nB1\nB2\n".to_vec()),
                // No fingerprint yet: Vector keeps no position.
                ("partial.log", b"no newline yet".to_vec()),
                ("tiny.log", b"x".to_vec()),
            ],
        },
        Source {
            id: "files_two_lines",
            folder: "two",
            settings: FingerprintSettings {
                lines: 2,
                ..FingerprintSettings::default()
            },
            files: vec![
                ("two.log", b"line one\nline two\nline three\n".to_vec()),
                // Same first line as two.log, different second line: distinct with lines: 2.
                ("two_b.log", b"line one\nanother two\n".to_vec()),
                ("one_line.log", b"only one line\n".to_vec()),
            ],
        },
        Source {
            id: "files_header",
            folder: "header",
            settings: FingerprintSettings {
                ignored_header_bytes: 16,
                ..FingerprintSettings::default()
            },
            files: vec![
                // Different 16-byte headers, the same first line after them: one fingerprint.
                ("hdr_a.log", b"HEADER-AAAAAAAA\nreal first\nmore\n".to_vec()),
                (
                    "hdr_b.log",
                    b"HEADER-BBBBBBBB\nreal first\nother\n".to_vec(),
                ),
                ("hdr_c.log", b"HEADER-CCCCCCCC\nanother first\n".to_vec()),
            ],
        },
        Source {
            id: "files_long",
            folder: "long",
            settings: FingerprintSettings {
                max_line_bytes: 64,
                ..FingerprintSettings::default()
            },
            files: vec![
                ("long.log", long_first_line),
                ("normal.log", b"short first\nsecond\n".to_vec()),
            ],
        },
    ]
}

struct VectorProcess(Child);

impl Drop for VectorProcess {
    fn drop(&mut self) {
        let _ = self.0.kill();
        let _ = self.0.wait();
    }
}

fn scratch_dir() -> PathBuf {
    let nanos = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap()
        .as_nanos();
    std::env::temp_dir().join(format!("hsm-bundled-vector-{}-{nanos}", std::process::id()))
}

fn config(root: &Path, sources: &[Source]) -> serde_json::Value {
    let mut source_map = serde_json::Map::new();
    for source in sources {
        let mut spec = json!({
            "type": "file",
            "include": [root.join("logs").join(source.folder).join("*.log")],
            "read_from": "beginning",
            "fingerprint": {
                "strategy": "checksum",
                "lines": source.settings.lines,
                "ignored_header_bytes": source.settings.ignored_header_bytes,
            },
        });
        if source.settings.max_line_bytes != DEFAULT_MAX_LINE_BYTES {
            spec["max_line_bytes"] = json!(source.settings.max_line_bytes);
        }
        source_map.insert(source.id.to_owned(), spec);
    }
    json!({
        "data_dir": root.join("data"),
        "sources": source_map,
        "sinks": {
            // Acknowledged, as the files sink of the standard host configuration is (point 7).
            "out": {
                "type": "blackhole",
                "inputs": ["files_*"],
                "acknowledgements": { "enabled": true },
            },
        },
    })
}

/// What the agent predicts per source: checksum -> the sizes of the files that have it.
fn predictions(root: &Path, sources: &[Source]) -> BTreeMap<&'static str, BTreeMap<u64, Vec<u64>>> {
    let mut all = BTreeMap::new();
    for source in sources {
        let mut by_checksum: BTreeMap<u64, Vec<u64>> = BTreeMap::new();
        for (name, content) in &source.files {
            let path = root.join("logs").join(source.folder).join(name);
            match fingerprint_file(&path, &source.settings).unwrap() {
                Fingerprint::Checksum(checksum) => by_checksum
                    .entry(checksum)
                    .or_default()
                    .push(content.len() as u64),
                Fingerprint::TooShort => {}
                Fingerprint::Compressed => panic!("{name} is not compressed"),
            }
        }
        all.insert(source.id, by_checksum);
    }
    all
}

/// Differences between what Vector wrote and what the agent predicts; empty when they agree.
fn mismatches(
    index: &CheckpointIndex,
    predicted: &BTreeMap<&'static str, BTreeMap<u64, Vec<u64>>>,
) -> Vec<String> {
    let mut problems = Vec::new();
    for (source, by_checksum) in predicted {
        for (checksum, sizes) in by_checksum {
            let positions: Vec<_> = index
                .positions(*checksum)
                .iter()
                .filter(|p| p.source == *source)
                .collect();
            match positions.as_slice() {
                [one] if sizes.contains(&one.position) => {}
                [one] => problems.push(format!(
                    "{source}: checksum {checksum:#018x} at {}, files of {sizes:?} bytes",
                    one.position
                )),
                [] => problems.push(format!(
                    "{source}: no position for checksum {checksum:#018x}"
                )),
                many => problems.push(format!(
                    "{source}: {} positions for {checksum:#018x}",
                    many.len()
                )),
            }
        }
        let held = index.count_for(source);
        if held != by_checksum.len() {
            problems.push(format!(
                "{source}: Vector holds {held} positions, the agent predicts {}",
                by_checksum.len()
            ));
        }
    }
    problems
}

#[test]
#[ignore = "needs the bundled Vector binary in HSM_VECTOR_BIN; build-deb.sh and the agent lanes run it"]
fn the_agent_reads_the_checkpoints_of_the_bundled_vector() {
    let vector = std::env::var_os("HSM_VECTOR_BIN")
        .map(PathBuf::from)
        .expect("HSM_VECTOR_BIN must name the Vector binary the package ships");
    assert!(
        vector.is_file(),
        "HSM_VECTOR_BIN={} is not a file",
        vector.display()
    );

    let root = scratch_dir();
    let sources = sources();
    for source in &sources {
        let folder = root.join("logs").join(source.folder);
        fs::create_dir_all(&folder).unwrap();
        for (name, content) in &source.files {
            fs::write(folder.join(name), content).unwrap();
        }
    }
    fs::create_dir_all(root.join("data")).unwrap();
    let config_path = root.join("vector.json");
    fs::write(
        &config_path,
        serde_json::to_vec_pretty(&config(&root, &sources)).unwrap(),
    )
    .unwrap();

    let predicted = predictions(&root, &sources);
    // Both sides of every rule are exercised.
    assert_eq!(
        predicted["files_default"].len(),
        3,
        "plain, crlf and one for the duplicates"
    );
    assert_eq!(
        predicted["files_two_lines"].len(),
        2,
        "two.log and two_b.log differ in line two"
    );
    assert_eq!(
        predicted["files_header"].len(),
        2,
        "hdr_a and hdr_b share a fingerprint"
    );
    assert_eq!(predicted["files_long"].len(), 2);

    let log_path = root.join("vector.log");
    let log = fs::File::create(&log_path).unwrap();
    let mut command = Command::new(&vector);
    command
        .arg("--config")
        .arg(&config_path)
        .env_clear()
        .stdin(Stdio::null())
        .stdout(log.try_clone().unwrap())
        .stderr(log);
    // An environment of its own: on Windows only what the system itself needs.
    #[cfg(windows)]
    for name in ["SystemRoot", "SystemDrive", "TEMP", "TMP"] {
        if let Some(value) = std::env::var_os(name) {
            command.env(name, value);
        }
    }
    let mut vector_process = VectorProcess(command.spawn().expect("start Vector"));

    let started = Instant::now();
    let problems = loop {
        let mut problems = match CheckpointIndex::read(&root.join("data")) {
            Ok(index) => mismatches(&index, &predicted),
            Err(error) => vec![error.to_string()],
        };
        if problems.is_empty() || started.elapsed() > DEADLINE {
            break problems;
        }
        if let Ok(Some(status)) = vector_process.0.try_wait() {
            problems.push(format!("Vector exited early ({status})"));
            break problems;
        }
        thread::sleep(Duration::from_millis(250));
    };

    if !problems.is_empty() {
        let mut report = String::new();
        for source in &sources {
            let file = root.join("data").join(source.id).join("checkpoints.json");
            report += &format!(
                "\n{}: {}",
                file.display(),
                fs::read_to_string(&file).unwrap_or_else(|e| e.to_string())
            );
        }
        report += &format!(
            "\nVector's log:\n{}",
            fs::read_to_string(&log_path).unwrap_or_default()
        );
        panic!(
            "the agent and the bundled Vector disagree after {:?}:\n{}{report}",
            started.elapsed(),
            problems.join("\n")
        );
    }

    drop(vector_process);
    let _ = fs::remove_dir_all(&root);
}

/// The scratch folder by its long name: a Windows agent refuses an 8.3 name (`USERNA~1`) in a
/// `root`, and the path of `%TEMP%` often holds one.
#[cfg(feature = "helper")]
fn long_scratch_dir() -> PathBuf {
    let dir = scratch_dir();
    fs::create_dir_all(&dir).unwrap();
    let dir = fs::canonicalize(&dir).unwrap().display().to_string();
    PathBuf::from(dir.strip_prefix(r"\\?\").unwrap_or(&dir))
}

/// #2118, part 3: a module's kind whose parsing has a start pattern. The agent renders the
/// `file` source (`schema::render`, as it writes it into Vector's folder) and the bundled Vector
/// reads a file of two records, the first a stack trace of four lines: two events arrive, the
/// stack trace as one, its lines joined by line breaks. The sink is a local file instead of the
/// store.
#[cfg(feature = "helper")]
#[test]
#[ignore = "needs the bundled Vector binary in HSM_VECTOR_BIN; build-deb.sh and the agent lanes run it"]
fn a_start_pattern_makes_a_stack_trace_one_event() {
    use hsm_linux_probe_logs::policy::Policy;
    use hsm_linux_probe_logs::schema;
    use serde_json::Value;

    let vector = std::env::var_os("HSM_VECTOR_BIN")
        .map(PathBuf::from)
        .expect("HSM_VECTOR_BIN must name the Vector binary the package ships");

    let root = long_scratch_dir();
    let folder = root.join("logs").join("api");
    fs::create_dir_all(&folder).unwrap();
    fs::create_dir_all(root.join("data")).unwrap();
    let stack_trace = [
        "2026-12-08 10:00:00.120 ERROR Request failed",
        "System.InvalidOperationException: The order is closed",
        "   at Billing.Api.Orders.Close(Int64 id)",
        "   at Billing.Api.Program.Main()",
    ];
    let next = "2026-12-08 10:00:01.005 INFO Request done";
    fs::write(
        folder.join("2026-12-08 Info.log"),
        format!("{}\n{next}\n", stack_trace.join("\n")),
    )
    .unwrap();

    let pattern = r"^\d{4}-\d{2}-\d{2} ";
    let folder_text = folder.display().to_string();
    let (spec, policy) = if cfg!(windows) {
        let policy = Policy::parse_for(
            &json!({"sinkHosts": ["logs.example.com"], "readRoots": [folder_text]}).to_string(),
            hsm_linux_probe_logs::platform::Platform::windows(r"C:\ProgramData").unwrap(),
        )
        .unwrap();
        let spec = json!({"sources": {"api": {
            "type": "file", "root": folder_text, "include": ["* Info.log"],
            "maxLineBytes": 4194304, "retentionSecs": 2592000,
            "logFilesOnly": true, "startPattern": pattern
        }}});
        (spec, policy)
    } else {
        let policy = Policy::parse(
            &json!({"sinkHosts": ["logs.example.com"], "readRoots": [folder_text]}).to_string(),
        )
        .unwrap();
        let spec = json!({"sources": {"api": {
            "type": "file", "include": [format!("{folder_text}/* Info.log")],
            "maxLineBytes": 4194304, "retentionSecs": 2592000,
            "logFilesOnly": true, "startPattern": pattern
        }}});
        (spec, policy)
    };
    let rendered: Value = serde_json::from_str(&schema::render(&spec, &policy).unwrap()).unwrap();
    assert_eq!(
        rendered["sources"]["api"]["multiline"]["mode"],
        "halt_before"
    );

    let out = root.join("out.json");
    let config_path = root.join("vector.json");
    fs::write(
        &config_path,
        serde_json::to_vec_pretty(&json!({
            "data_dir": root.join("data"),
            "sources": rendered["sources"],
            "sinks": {"out": {
                "type": "file", "inputs": ["api"], "path": out,
                "encoding": {"codec": "json"},
            }},
        }))
        .unwrap(),
    )
    .unwrap();

    let log_path = root.join("vector.log");
    let log = fs::File::create(&log_path).unwrap();
    let mut command = Command::new(&vector);
    command
        .arg("--config")
        .arg(&config_path)
        .env_clear()
        .stdin(Stdio::null())
        .stdout(log.try_clone().unwrap())
        .stderr(log);
    #[cfg(windows)]
    for name in ["SystemRoot", "SystemDrive", "TEMP", "TMP"] {
        if let Some(value) = std::env::var_os(name) {
            command.env(name, value);
        }
    }
    let mut vector_process = VectorProcess(command.spawn().expect("start Vector"));

    // The last record is sent once no line followed it for the multiline timeout.
    let started = Instant::now();
    let messages = loop {
        let messages: Vec<String> = fs::read_to_string(&out)
            .unwrap_or_default()
            .lines()
            .map(|line| {
                let event: Value = serde_json::from_str(line).unwrap();
                event["message"].as_str().unwrap().to_owned()
            })
            .collect();
        if messages.len() >= 2 || started.elapsed() > DEADLINE {
            break messages;
        }
        if let Ok(Some(status)) = vector_process.0.try_wait() {
            panic!(
                "Vector exited early ({status}):\n{}",
                fs::read_to_string(&log_path).unwrap_or_default()
            );
        }
        thread::sleep(Duration::from_millis(250));
    };
    // Nothing more arrives after the two.
    thread::sleep(Duration::from_secs(2));
    let total = fs::read_to_string(&out).unwrap_or_default().lines().count();
    drop(vector_process);

    assert_eq!(
        messages,
        vec![stack_trace.join("\n"), next.to_string()],
        "Vector's log:\n{}",
        fs::read_to_string(&log_path).unwrap_or_default()
    );
    assert_eq!(total, 2, "events beyond the two records");
    let _ = fs::remove_dir_all(&root);
}
