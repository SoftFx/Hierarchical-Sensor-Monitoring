//! How a `docker_logs` source of the server's schema is read since #2208: as Docker's own
//! json-file logs, with Vector's `file` source. Vector has no access to the Docker socket.
//!
//! The server names containers, never a path. The helper finds them in Docker's folder
//! (`crate::containers`) and writes them into the source's `found`; from that a source `x` becomes
//!
//! * the source `x__files`: the log file of each container, the rotated files Docker may keep of
//!   it, and the copies of its compressed ones (`crate::unpack`). Paths are explicit, since Vector
//!   may not list Docker's folder; a file that is not there yet is read when it comes;
//! * `x__parse`: Docker's JSON line becomes the event's message, stream and time; lines from before
//!   the source read the container are dropped;
//! * `x__parts`: the parts Docker cuts a line longer than 16 KB into are one line again;
//! * `x__line`: without its line break;
//! * with a start pattern `x__lines` and `x__records`: the lines up to the next one that matches are
//!   one record; lines before the first match are records of their own, as Vector's `multiline`;
//! * `x`: the fields Vector's `docker_logs` source gives, so whatever reads `x` sees what it always
//!   did. It drops what another source reads instead (`leftOut`): the position goes on meanwhile,
//!   so a source that takes a container back goes on from there.

use serde_json::{json, Map, Value};

use crate::fingerprint::FingerprintSettings;
use crate::platform::Platform;
use crate::schema::{DockerLogsSourceSpec, NamedContainer, MULTILINE_TIMEOUT_MS};
use crate::topology::{container_files, CONTAINER_FILES};

/// How Vector tells those files apart, for the copies of the compressed ones (`crate::unpack`).
pub fn fingerprint() -> FingerprintSettings {
    FingerprintSettings {
        max_line_bytes: MAX_LINE_BYTES,
        ..FingerprintSettings::default()
    }
}

/// What the generated components add to the source's id; no id of the server's may end with one.
pub const SUFFIXES: [&str; 6] = [
    CONTAINER_FILES,
    "__parse",
    "__parts",
    "__line",
    "__lines",
    "__records",
];

/// The longest line of a json-file log that is read: 16 KB of a container's output with every
/// byte escaped, and the attributes Docker may add.
pub const MAX_LINE_BYTES: usize = 256 * 1024;

/// How long a line without its end (a container that stopped in the middle of one) waits.
const PART_TIMEOUT_MS: u64 = 5000;
/// The longest a record that goes on growing is kept, and the most lines of one.
const RECORD_PERIOD_MS: u64 = 5000;
const RECORD_LINES: u64 = 1000;

/// The first line of the last transform: the source's container names, for [`filters_of`].
const NAMES: &str = "# containers ";

/// `text` as a VRL string. Everything but plain characters is escaped: a label must not end the
/// string, start a template (`{{`), or be taken for a login (`SECRET[`) or a variable (`$`).
fn vrl_string(text: &str) -> String {
    let mut out = String::from("\"");
    for c in text.chars() {
        if c.is_ascii_alphanumeric() || " _-./:,;=@+*#%&()<>!?|~^'".contains(c) {
            out.push(c);
        } else {
            out.push_str(&format!("\\u{{{:x}}}", u32::from(c)));
        }
    }
    out.push('"');
    out
}

/// `pattern` as a VRL regex literal, as the server writes its own: only a `'` that nothing escapes
/// needs it. The pattern compiles ([`crate::schema::check_start_pattern`]).
fn vrl_regex(pattern: &str) -> String {
    let mut out = String::from("r'");
    let mut escaped = false;
    for c in pattern.chars() {
        if c == '\'' && !escaped {
            out.push('\\');
        }
        escaped = c == '\\' && !escaped;
        out.push(c);
    }
    out.push('\'');
    out
}

/// The VRL line that drops the containers of `names`, if there are any.
fn drop_of(names: &[&NamedContainer]) -> String {
    let tests: Vec<String> = names
        .iter()
        .map(|left| {
            let name = vrl_string(&left.name);
            if left.prefix {
                format!("starts_with(hsm_c, {name})")
            } else {
                format!("hsm_c == {name}")
            }
        })
        .collect();
    if tests.is_empty() {
        return String::new();
    }
    format!(
        "hsm_c = string(hsm_f.container_name) ?? \"\"\nif {} {{ abort }}\n",
        tests.join(" || ")
    )
}

/// The Vector components of the source `id` (see the module): what goes into `sources` and
/// `transforms`.
pub fn render(
    id: &str,
    docker: &DockerLogsSourceSpec,
    platform: &Platform,
    sources: &mut Map<String, Value>,
    transforms: &mut Map<String, Value>,
) {
    let part = |suffix: &str| format!("{id}{suffix}");
    let containers = platform.containers.display();
    let mut files = Vec::new();
    let mut read = |id: String, include: Vec<String>| {
        sources.insert(
            id.clone(),
            json!({
                "type": "file",
                "include": include,
                "read_from": "beginning",
                // A record goes on in the next file: the older one is read to its end first.
                "oldest_first": true,
                "max_line_bytes": MAX_LINE_BYTES,
                "glob_minimum_cooldown_ms": 1000,
            }),
        );
        files.push(id);
    };
    let mut since = Vec::new();
    let mut fields = Vec::new();
    for found in &docker.found {
        let log = format!("{containers}/{0}/{0}-json.log", found.id);
        let rotated = (1..=found.rotated).rev().map(|n| format!("{log}.{n}"));
        let mut include: Vec<String> = rotated.collect();
        include.push(log);
        if found.compressed {
            include.push(format!(
                "{}/{}/*.log",
                platform.unpacked.display(),
                found.id
            ));
        }
        read(container_files(id, &found.id), include);
        since.push(format!("\"{}\": {}", found.id, found.since_ms));
        let labels: Vec<String> = found
            .labels
            .iter()
            .map(|(key, value)| format!("{}: {}", vrl_string(key), vrl_string(value)))
            .collect();
        fields.push(format!(
            "\"{}\": {{\"container_name\": {}, \"container_created_at\": {}, \"image\": {}, \"label\": {{{}}}}}",
            found.id,
            vrl_string(&found.name),
            vrl_string(&found.created),
            vrl_string(&found.image),
            labels.join(", ")
        ));
    }
    if docker.found.is_empty() {
        // Vector needs one; no container has this id.
        let none = format!("{containers}/none/none-json.log");
        read(part(CONTAINER_FILES), vec![none]);
    }
    let parse = format!(
        r#"hsm_text = string!(.message)
hsm_line, hsm_e = parse_json(hsm_text)
if hsm_e != null || !is_object(hsm_line) {{
  # A crash of the host leaves NUL bytes before the next good line. What is no line of Docker's is
  # kept as it is.
  hsm_text = replace(hsm_text, r'^\x00+', "")
  if hsm_text == "" {{ abort }}
  hsm_line, hsm_e = parse_json(hsm_text)
  if hsm_e != null || !is_object(hsm_line) {{ hsm_line = {{"log": hsm_text + "\n"}} }}
}}
hsm_id = string(split(string!(.file), "/")[-2]) ?? ""
hsm_time = parse_timestamp(hsm_line.time, "%+") ?? now()
hsm_since = int(get({{{}}}, [hsm_id]) ?? null) ?? 0
if to_unix_timestamp(hsm_time, unit: "milliseconds") < hsm_since {{ abort }}
.message = string(hsm_line.log) ?? ""
.stream = string(hsm_line.stream) ?? "stdout"
.timestamp = hsm_time
.container_id = hsm_id
del(.file)
"#,
        since.join(", ")
    );
    transforms.insert(
        part("__parse"),
        json!({"type": "remap", "inputs": files, "source": parse}),
    );
    transforms.insert(
        part("__parts"),
        json!({
            "type": "reduce",
            "inputs": [part("__parse")],
            "group_by": ["container_id", "stream"],
            "merge_strategies": {"timestamp": "discard", "message": "concat_raw"},
            "ends_when": "ends_with(string!(.message), \"\\n\")",
            "expire_after_ms": PART_TIMEOUT_MS,
            "flush_period_ms": 250,
        }),
    );
    transforms.insert(
        part("__line"),
        json!({
            "type": "remap",
            "inputs": [part("__parts")],
            "source": ".message = replace(string!(.message), r'\\r?\\n$', \"\")\n",
        }),
    );
    let mut last = part("__line");
    if let Some(pattern) = &docker.start_pattern {
        let starts = |line: &str| format!("match(string!({line}), {})", vrl_regex(pattern));
        transforms.insert(
            part("__lines"),
            json!({
                "type": "reduce",
                "inputs": [last],
                "group_by": ["container_id", "stream"],
                "merge_strategies": {"timestamp": "array", "message": "array"},
                "starts_when": starts(".message"),
                "expire_after_ms": MULTILINE_TIMEOUT_MS,
                "flush_period_ms": 250,
                "end_every_period_ms": RECORD_PERIOD_MS,
                "max_events": RECORD_LINES,
            }),
        );
        let records = format!(
            r#"hsm_l = array(.message) ?? [.message]
hsm_t = array(.timestamp) ?? [.timestamp]
if {} {{
  .message = join!(hsm_l, "\n")
  .timestamp = hsm_t[0]
}} else {{
  hsm_event = object!(.)
  hsm_out = []
  for_each(hsm_l) -> |index, line| {{
    hsm_out = push(hsm_out, merge(hsm_event, {{"message": line, "timestamp": get(hsm_t, [index]) ?? null}}))
  }}
  . = hsm_out
}}
"#,
            starts("hsm_l[0]")
        );
        transforms.insert(
            part("__records"),
            json!({"type": "remap", "inputs": [part("__lines")], "source": records}),
        );
        last = part("__records");
    }
    let left: Vec<&NamedContainer> = docker.left_out.iter().map(|left| &left.container).collect();
    let fields = format!(
        r#"{NAMES}{}
hsm_f = object(get({{{}}}, [.container_id]) ?? null) ?? {{}}
{}. = merge(., hsm_f)
.container_created_at = parse_timestamp(.container_created_at, "%+") ?? null
.source_type = "docker_logs"
"#,
        json!(docker.include_containers),
        fields.join(", "),
        drop_of(&left),
    );
    transforms.insert(
        id.to_string(),
        json!({"type": "remap", "inputs": [last], "source": fields}),
    );
}

/// The container names of the source `id`, as the server sent them, from its rendered file;
/// `None`: not a container source's file.
pub fn filters_of(file: &Value, id: &str) -> Option<Vec<String>> {
    let source = file.get("transforms")?.get(id)?.get("source")?.as_str()?;
    serde_json::from_str(source.lines().next()?.strip_prefix(NAMES)?).ok()
}
