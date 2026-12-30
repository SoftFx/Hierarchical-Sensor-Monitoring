use std::cell::{RefCell, UnsafeCell};
use std::collections::VecDeque;
use std::ffi::{c_char, CStr, CString};
use std::panic::{catch_unwind, AssertUnwindSafe};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU8, Ordering};
use std::sync::Mutex;
use std::time::{Instant, SystemTime};

use hsm_linux_probe_logs::host_config::HostConfiguration;
use hsm_linux_probe_logs::platform::Platform;
use hsm_linux_probe_logs::policy::{allow_read_root, allow_system_log, Allowed};
use hsm_linux_probe_logs::product_keys;
use hsm_linux_probe_logs::sensors::{
    self, source_path, Delivery, HandedOver, Readings, SensorStatus, Wanted, WINDOWS,
};
use hsm_linux_probe_logs::shipper::{ConfigurationFetch, LogLevel, ServedKey, Shipper};
use hsm_linux_probe_logs::status::Status;
use hsm_linux_probe_logs::win::agent::{self as win_agent, Layout, WindowsAgent};
use hsm_linux_probe_logs::win::service::HostCallbacks;
use serde::Deserialize;
use serde_json::{json, Value};

/// `hsm_logs_t`: one host's product logs between passes.
///
/// A pass calls the host's callbacks, a callback may call back into the library, and the agent
/// may call from more than one thread. One atomic state word decides who may touch the agent,
/// every transition a single compare-and-swap:
///
/// * a pass: `IDLE -> BUSY` on entry (anything else: refused, the agent untouched), and on exit
///   `BUSY -> IDLE`; when that fails the state is `BUSY_CLOSE` (a close came during the pass), and
///   the pass frees the agent and sets `CLOSED`;
/// * a close: `IDLE -> CLOSED` frees the agent; `BUSY -> BUSY_CLOSE` leaves it to the running pass;
///   `BUSY_CLOSE` or `CLOSED`: nothing more to do.
///
/// So the agent is freed exactly once, by the one thread that won it, and only while no pass
/// holds it. The handle's own allocation (this state word) is never freed: a call that races a
/// close, or comes after it, reads `CLOSED` and returns an error instead of touching freed memory.
/// That costs a few bytes per handle the process ever opened; the contract is still that a handle
/// is not used after `hsm_logs_close`.
pub struct HsmLogs {
    state: AtomicU8,
    agent: UnsafeCell<Option<WindowsAgent>>,
    /// Tests only: how many times the agent was freed, and how many of them by a pass.
    #[cfg(test)]
    freed: std::sync::atomic::AtomicUsize,
    #[cfg(test)]
    freed_by_pass: std::sync::atomic::AtomicUsize,
}

const IDLE: u8 = 0;
const BUSY: u8 = 1;
const BUSY_CLOSE: u8 = 2;
const CLOSED: u8 = 3;

impl HsmLogs {
    /// Free the agent. Only the thread that moved the state to `CLOSED` calls it.
    ///
    /// # Safety
    /// The caller won the agent (no other reference to it exists, nor can one be made).
    unsafe fn free_agent(&self) {
        let agent = (*self.agent.get()).take();
        let _ = catch_unwind(AssertUnwindSafe(|| drop(agent)));
        #[cfg(test)]
        self.freed.fetch_add(1, Ordering::SeqCst);
    }

    /// The end of a pass that won `IDLE -> BUSY`.
    fn leave(&self) {
        if self
            .state
            .compare_exchange(BUSY, IDLE, Ordering::AcqRel, Ordering::Acquire)
            .is_err()
        {
            // BUSY_CLOSE: only this pass can leave it, so the agent is still ours.
            // SAFETY: the pass holds the agent until it stores CLOSED.
            unsafe { self.free_agent() };
            #[cfg(test)]
            self.freed_by_pass.fetch_add(1, Ordering::SeqCst);
            self.state.store(CLOSED, Ordering::Release);
        }
    }
}

/// Runs `body`, turning an `Err` or a panic into `None` with `*error` set.
fn guarded<T>(error: *mut *mut c_char, body: impl FnOnce() -> Result<T, String>) -> Option<T> {
    if !error.is_null() {
        // SAFETY: the caller's out-parameter.
        unsafe { *error = std::ptr::null_mut() };
    }
    let outcome = match catch_unwind(AssertUnwindSafe(body)) {
        Ok(outcome) => outcome,
        Err(panic) => {
            let what = panic
                .downcast_ref::<&str>()
                .map(|text| text.to_string())
                .or_else(|| panic.downcast_ref::<String>().cloned())
                .unwrap_or_else(|| "unknown".into());
            Err(format!("product logs: internal error (panic: {what})"))
        }
    };
    match outcome {
        Ok(value) => Some(value),
        Err(message) => {
            if !error.is_null() {
                // SAFETY: as above; the string is freed with hsm_logs_free.
                unsafe { *error = into_c(message) };
            }
            None
        }
    }
}

fn into_c(text: String) -> *mut c_char {
    let text = text.replace('\0', "\u{fffd}");
    CString::new(text).expect("no NUL left").into_raw()
}

/// A required UTF-8 argument.
///
/// # Safety
/// `text` is NULL or a NUL-terminated string.
unsafe fn text<'a>(text: *const c_char, what: &str) -> Result<&'a str, String> {
    if text.is_null() {
        return Err(format!("{what} is NULL"));
    }
    CStr::from_ptr(text)
        .to_str()
        .map_err(|_| format!("{what} is not UTF-8"))
}

/// # Safety
/// `layout_json` is a NUL-terminated string, `host` points at an `hsm_logs_host_t`, `error` is
/// NULL or writable.
#[no_mangle]
pub unsafe extern "C" fn hsm_logs_open(
    layout_json: *const c_char,
    host: *const HostCallbacks,
    error: *mut *mut c_char,
) -> *mut HsmLogs {
    guarded(error, || {
        let layout: Layout = serde_json::from_str(text(layout_json, "layout_json")?)
            .map_err(|error| format!("layout_json: {error}"))?;
        if host.is_null() {
            return Err("host is NULL".into());
        }
        let agent = WindowsAgent::open(&layout, *host)?;
        Ok(Box::into_raw(Box::new(HsmLogs {
            state: AtomicU8::new(IDLE),
            agent: UnsafeCell::new(Some(agent)),
            #[cfg(test)]
            freed: std::sync::atomic::AtomicUsize::new(0),
            #[cfg(test)]
            freed_by_pass: std::sync::atomic::AtomicUsize::new(0),
        })))
    })
    .unwrap_or(std::ptr::null_mut())
}

#[cfg(test)]
thread_local! {
    /// Tests only: make the next pass panic inside the boundary.
    static PANIC_IN_PASS: std::cell::Cell<bool> = const { std::cell::Cell::new(false) };
}

/// # Safety
/// `logs` came from [`hsm_logs_open`]; `handover_path` is a NUL-terminated string; `error` is NULL
/// or writable.
#[no_mangle]
pub unsafe extern "C" fn hsm_logs_pass(
    logs: *mut HsmLogs,
    handover_path: *const c_char,
    wall_ms: i64,
    error: *mut *mut c_char,
) -> *mut c_char {
    let Some(handle) = logs.as_ref() else {
        return guarded(error, || Err::<*mut c_char, _>("logs is NULL".into()))
            .unwrap_or(std::ptr::null_mut());
    };
    // The one deciding step: only a pass that moves IDLE -> BUSY touches the agent.
    if let Err(state) =
        handle
            .state
            .compare_exchange(IDLE, BUSY, Ordering::AcqRel, Ordering::Acquire)
    {
        let message = if state == CLOSED {
            "hsm_logs_pass: the handle is closed: not run"
        } else {
            "hsm_logs_pass: the handle is in a pass already (called from a callback, or from \
             another thread): not run"
        };
        return guarded(error, || Err::<*mut c_char, _>(message.into()))
            .unwrap_or(std::ptr::null_mut());
    }
    let status = guarded(error, || {
        let handover = text(handover_path, "handover_path")?;
        #[cfg(test)]
        if PANIC_IN_PASS.with(|flag| flag.replace(false)) {
            panic!("injected");
        }
        // SAFETY: this pass moved the state to BUSY: no other reference to the agent exists until
        // `leave`, and nothing else frees it meanwhile (a close only marks BUSY_CLOSE).
        let agent = (*handle.agent.get())
            .as_mut()
            .ok_or("hsm_logs_pass: no agent (closed)")?;
        let status = agent.pass(
            Path::new(handover),
            SystemTime::now(),
            Instant::now(),
            wall_ms,
        );
        Ok(into_c(status.render()))
    })
    .unwrap_or(std::ptr::null_mut());
    // After a panic too: catch_unwind returned above.
    handle.leave();
    status
}

/// `delivery_json`, as the header describes it.
#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct DeliveryJson {
    #[serde(default)]
    wanted: Option<String>,
    #[serde(default)]
    handed_over: Option<HandedOverJson>,
    #[serde(default)]
    problem: Option<String>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct HandedOverJson {
    version: String,
    #[serde(default)]
    at_mono_ns: u64,
}

impl From<DeliveryJson> for Delivery {
    fn from(json: DeliveryJson) -> Delivery {
        Delivery {
            wanted: json.wanted.map(|wanted| {
                if wanted == sensors::NOTHING {
                    Wanted::Nothing
                } else {
                    Wanted::Version(wanted)
                }
            }),
            handed_over: json.handed_over.map(|handed_over| HandedOver {
                version: handed_over.version,
                at_mono_ns: handed_over.at_mono_ns,
            }),
            problem: json.problem,
        }
    }
}

fn status_text(status: SensorStatus) -> &'static str {
    match status {
        SensorStatus::Ok => "ok",
        SensorStatus::Error => "error",
    }
}

/// The values a [`Readings`] means, in the header's JSON.
pub fn readings_json(readings: &Readings) -> Value {
    let mut values = vec![
        json!({"path": sensors::path(sensors::RUNNING), "type": "bool",
                                 "value": readings.running, "status": "ok"}),
    ];
    // A survey that could not see every file: both lag sensors are Error with why.
    for (name, lag) in [
        (sensors::UNDELIVERED_BYTES, readings.undelivered_bytes),
        (
            sensors::OLDEST_UNDELIVERED,
            readings.oldest_undelivered_secs,
        ),
    ] {
        let mut value = json!({"path": sensors::path(name), "type": "int", "value": lag,
                               "status": "ok"});
        if let Some(why) = &readings.lag_incomplete {
            value["status"] = json!("error");
            value["comment"] = json!(why);
        }
        values.push(value);
    }
    if let Some(errors) = readings.errors {
        values.push(
            json!({"path": sensors::path(sensors::ERRORS), "type": "int",
                           "value": errors, "status": "ok"}),
        );
    }
    if let Some(discarded) = readings.discarded {
        values.push(
            json!({"path": sensors::path(sensors::DISCARDED_EVENTS), "type": "int",
                           "value": discarded, "status": "ok"}),
        );
    }
    if let Some(counted) = &readings.undelivered_deleted {
        let mut value = json!({"path": sensors::path(sensors::UNDELIVERED_FILES_DELETED),
                               "type": "int", "value": counted.value,
                               "status": status_text(counted.status)});
        if let Some(comment) = &counted.comment {
            value["comment"] = json!(comment);
        }
        values.push(value);
    }
    let mut not_read = json!({"path": sensors::path(sensors::NOT_READ), "type": "int",
                              "value": readings.not_read.value,
                              "status": status_text(readings.not_read.status)});
    if let Some(comment) = &readings.not_read.comment {
        not_read["comment"] = json!(comment);
    }
    values.push(not_read);
    if let Some((text, status)) = &readings.configuration {
        let mut value = json!({"path": sensors::path(sensors::CONFIGURATION), "type": "string",
                               "value": text, "status": status_text(*status)});
        // The `local` folder's line (#2118 part 8).
        if let Some(comment) = &readings.configuration_comment {
            value["comment"] = json!(comment);
        }
        values.push(value);
    }
    for (id, state, detail) in &readings.sources {
        let mut value = json!({"path": source_path(id), "type": "string", "value": state,
                               "status": status_text(sensors::source_status(state, detail.as_deref()))});
        if let Some(detail) = detail {
            value["comment"] = json!(detail);
        }
        values.push(value);
    }
    Value::Array(values)
}

/// # Safety
/// `status_json` is a NUL-terminated string; `previous_status_json` and `delivery_json` are NULL
/// or NUL-terminated strings; `error` is NULL or writable.
#[no_mangle]
pub unsafe extern "C" fn hsm_logs_readings(
    status_json: *const c_char,
    previous_status_json: *const c_char,
    delivery_json: *const c_char,
    error: *mut *mut c_char,
) -> *mut c_char {
    guarded(error, || {
        let status = Status::parse(text(status_json, "status_json")?)?;
        let previous = if previous_status_json.is_null() {
            None
        } else {
            Some(Status::parse(text(
                previous_status_json,
                "previous_status_json",
            )?)?)
        };
        let delivery: Option<Delivery> = if delivery_json.is_null() {
            None
        } else {
            let json: DeliveryJson = serde_json::from_str(text(delivery_json, "delivery_json")?)
                .map_err(|error| format!("delivery_json: {error}"))?;
            Some(json.into())
        };
        let readings = Readings::on(&WINDOWS, &status, previous.as_ref(), delivery.as_ref());
        Ok(into_c(readings_json(&readings).to_string()))
    })
    .unwrap_or(std::ptr::null_mut())
}

/// # Safety
/// `configuration` is a NUL-terminated string; `error` is NULL or writable.
#[no_mangle]
pub unsafe extern "C" fn hsm_logs_host_configuration_version(
    configuration: *const c_char,
    error: *mut *mut c_char,
) -> *mut c_char {
    guarded(error, || {
        let configuration = HostConfiguration::parse(text(configuration, "configuration")?)?;
        Ok(into_c(configuration.version))
    })
    .unwrap_or(std::ptr::null_mut())
}

/// # Safety
/// `policy_text`, `program_data` and `folder` are NUL-terminated strings; `error` is NULL or
/// writable.
#[no_mangle]
pub unsafe extern "C" fn hsm_logs_allow_read_root(
    policy_text: *const c_char,
    program_data: *const c_char,
    folder: *const c_char,
    error: *mut *mut c_char,
) -> *mut c_char {
    guarded(error, || {
        let platform = Platform::windows(text(program_data, "program_data")?)?;
        let allowed = allow_read_root(
            text(policy_text, "policy_text")?,
            platform,
            text(folder, "folder")?,
        )?;
        let answer = match allowed {
            Allowed::Added { folder, text } => json!({
                "folder": folder.to_string_lossy(),
                "added": true,
                "policy": text,
            }),
            Allowed::Covered { folder, root } => json!({
                "folder": folder.to_string_lossy(),
                "added": false,
                "coveredBy": root.to_string_lossy(),
            }),
        };
        Ok(into_c(answer.to_string()))
    })
    .unwrap_or(std::ptr::null_mut())
}

/// # Safety
/// `policy_text` and `program_data` are NUL-terminated strings; `error` is NULL or writable.
#[no_mangle]
pub unsafe extern "C" fn hsm_logs_allow_system_log(
    policy_text: *const c_char,
    program_data: *const c_char,
    error: *mut *mut c_char,
) -> *mut c_char {
    guarded(error, || {
        let platform = Platform::windows(text(program_data, "program_data")?)?;
        let edited = allow_system_log(text(policy_text, "policy_text")?, platform)?;
        // The file as it is when it allows the log already: an empty text, never a policy.
        Ok(into_c(edited.unwrap_or_default()))
    })
    .unwrap_or(std::ptr::null_mut())
}

/// The bytes `bytes`..`bytes + length` (NULL with 0: none).
///
/// # Safety
/// `bytes` is NULL or points at `length` readable bytes.
unsafe fn bytes<'a>(bytes: *const c_char, length: usize) -> Result<&'a [u8], String> {
    if bytes.is_null() {
        return if length == 0 {
            Ok(&[])
        } else {
            Err("the file's bytes are NULL".into())
        };
    }
    Ok(std::slice::from_raw_parts(bytes as *const u8, length))
}

/// An optional UTF-8 argument (NULL: none).
///
/// # Safety
/// `text` is NULL or a NUL-terminated string.
unsafe fn optional<'a>(value: *const c_char, what: &str) -> Result<Option<&'a str>, String> {
    if value.is_null() {
        Ok(None)
    } else {
        text(value, what).map(Some)
    }
}

/// # Safety
/// `file_bytes` points at `file_length` bytes (NULL with 0: an empty file); `own_key` is NULL or a
/// NUL-terminated string; `error` is NULL or writable.
#[no_mangle]
pub unsafe extern "C" fn hsm_logs_product_keys_parse(
    file_bytes: *const c_char,
    file_length: usize,
    own_key: *const c_char,
    error: *mut *mut c_char,
) -> *mut c_char {
    guarded(error, || {
        let parsed = product_keys::parse_bytes(
            bytes(file_bytes, file_length)?,
            optional(own_key, "own_key")?,
        );
        let keys: Vec<Value> = parsed
            .keys
            .iter()
            .map(|key| json!({"line": key.line(), "key": key.expose()}))
            .collect();
        Ok(into_c(json!({ "keys": keys }).to_string()))
    })
    .unwrap_or(std::ptr::null_mut())
}

/// One answer of a GET with another product's key, as the agent hands it over: `body` when it is
/// UTF-8, else `bodyHex` (the bytes as they came, so the answer is judged as on Linux).
#[derive(Deserialize)]
#[serde(deny_unknown_fields, rename_all = "camelCase")]
struct KeyAnswerJson {
    line: usize,
    #[serde(default)]
    status: Option<u16>,
    #[serde(default)]
    body: Option<String>,
    #[serde(default)]
    body_hex: Option<String>,
    #[serde(default)]
    error: Option<String>,
}

impl KeyAnswerJson {
    fn answer(&self) -> product_keys::Answer {
        match (self.status, &self.error) {
            (Some(status), _) => {
                let body = match &self.body_hex {
                    Some(hex) => from_hex(hex)?,
                    None => self.body.clone().unwrap_or_default().into_bytes(),
                };
                Ok((status, body))
            }
            (None, Some(error)) => Err(error.clone()),
            (None, None) => Err("no answer was handed over".into()),
        }
    }
}

/// `answers`' answer for `line` (none: "no answer was handed over").
fn answer_for(answers: &[KeyAnswerJson], line: usize) -> product_keys::Answer {
    answers.iter().find(|a| a.line == line).map_or_else(
        || Err("no answer was handed over".into()),
        KeyAnswerJson::answer,
    )
}

/// Bytes written as hexadecimal digits, two per byte.
fn from_hex(hex: &str) -> Result<Vec<u8>, String> {
    let digits = hex.as_bytes();
    if digits.len() % 2 != 0 {
        return Err("the answer's bytes are not hexadecimal".into());
    }
    digits
        .chunks(2)
        .map(|pair| {
            std::str::from_utf8(pair)
                .ok()
                .and_then(|pair| u8::from_str_radix(pair, 16).ok())
                .ok_or_else(|| "the answer's bytes are not hexadecimal".to_string())
        })
        .collect()
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields, rename_all = "camelCase")]
struct KeysReportJson {
    file: String,
    #[serde(default)]
    file_problem: Option<String>,
    #[serde(default)]
    answers: Vec<KeyAnswerJson>,
}

/// # Safety
/// `report_json` is a NUL-terminated string; `file_bytes` points at `file_length` bytes (NULL with
/// 0: an empty file); `own_key` is NULL or a NUL-terminated string; `error` is NULL or writable.
#[no_mangle]
pub unsafe extern "C" fn hsm_logs_product_keys_report(
    report_json: *const c_char,
    file_bytes: *const c_char,
    file_length: usize,
    own_key: *const c_char,
    error: *mut *mut c_char,
) -> *mut c_char {
    guarded(error, || {
        let input: KeysReportJson = serde_json::from_str(text(report_json, "report_json")?)
            .map_err(|e| format!("report_json: {e}"))?;
        let own_key = optional(own_key, "own_key")?;
        let parsed = match &input.file_problem {
            Some(problem) => product_keys::Parsed {
                keys: Vec::new(),
                problems: vec![product_keys::Problem::file(problem.clone())],
            },
            None => product_keys::parse_bytes(bytes(file_bytes, file_length)?, own_key),
        };
        // What the server says is quoted without any key the agent holds (#2118 part 6c).
        let keys = product_keys::keys_of(&parsed, own_key);
        let mut checks = Vec::new();
        for key in &parsed.keys {
            let answer = answer_for(&input.answers, key.line());
            checks.push((key.line(), product_keys::check_of(&answer, &keys)));
        }
        let report = product_keys::report(&input.file, &parsed, &checks);
        // The products whose logs the agent ships, by line (#2118 part 6c-2): their keys stay in
        // the file, never in the answer.
        let served: Vec<Value> = product_keys::served_lines(&checks)
            .into_iter()
            .map(|(line, product)| json!({"line": line, "product": product}))
            .collect();
        Ok(into_c(
            json!({"value": report.value, "error": report.error, "retrySoon": report.retry_soon,
                   "served": served, "complete": product_keys::complete(&parsed, &checks)})
            .to_string(),
        ))
    })
    .unwrap_or(std::ptr::null_mut())
}

/// # Safety
/// `file_bytes` points at `file_length` bytes (NULL with 0: no file yet); `key` is a NUL-terminated
/// string; `own_key` is NULL or a NUL-terminated string; `error` is NULL or writable.
#[no_mangle]
pub unsafe extern "C" fn hsm_logs_product_keys_add(
    file_bytes: *const c_char,
    file_length: usize,
    key: *const c_char,
    own_key: *const c_char,
    error: *mut *mut c_char,
) -> *mut c_char {
    guarded(error, || {
        let existing = std::str::from_utf8(bytes(file_bytes, file_length)?)
            .map_err(|_| "the file is not UTF-8 text; nothing was changed".to_string())?;
        let added =
            product_keys::add_key(existing, text(key, "key")?, optional(own_key, "own_key")?)?;
        let answer = match added {
            product_keys::Added::Added { line, text } => {
                json!({"added": true, "line": line, "text": text})
            }
            product_keys::Added::Present { line } => json!({"added": false, "line": line}),
        };
        Ok(into_c(answer.to_string()))
    })
    .unwrap_or(std::ptr::null_mut())
}

/// The answers the agent fetched before a round (#2118 part 6c-2), handed to the shared
/// [`Shipper`] in the order of the products served: the round asks once per product, in that
/// order.
#[derive(Default)]
pub struct Prefetched(RefCell<VecDeque<product_keys::Answer>>);

impl ConfigurationFetch for Prefetched {
    fn fetch(&self, _key: &str) -> product_keys::Answer {
        self.0
            .borrow_mut()
            .pop_front()
            .unwrap_or_else(|| Err("no answer was handed over".into()))
    }
}

/// `hsm_logs_shipper_t`: the rounds of the other products' fetches, between them. The agent's
/// fetch thread and its worker both call it; the lock serializes them.
pub struct HsmShipper {
    shipper: Mutex<Shipper<Prefetched>>,
}

impl HsmShipper {
    fn lock(&self) -> std::sync::MutexGuard<'_, Shipper<Prefetched>> {
        // A panic inside a round leaves the rounds' state as whole as a failed round does.
        self.shipper
            .lock()
            .unwrap_or_else(std::sync::PoisonError::into_inner)
    }
}

/// A seed for the rounds' jitter that differs between hosts and starts.
fn jitter_seed() -> u64 {
    use std::hash::{BuildHasher, Hash, Hasher};
    let mut hasher = std::collections::hash_map::RandomState::new().build_hasher();
    std::process::id().hash(&mut hasher);
    SystemTime::now().hash(&mut hasher);
    hasher.finish()
}

/// # Safety
/// `handover_dir` is a NUL-terminated string; `error` is NULL or writable.
#[no_mangle]
pub unsafe extern "C" fn hsm_logs_shipper_open(
    handover_dir: *const c_char,
    error: *mut *mut c_char,
) -> *mut HsmShipper {
    guarded(error, || {
        let dir = PathBuf::from(text(handover_dir, "handover_dir")?);
        let shipper = Shipper::new(
            dir,
            Prefetched::default(),
            jitter_seed(),
            win_agent::write_handover,
        );
        Ok(Box::into_raw(Box::new(HsmShipper {
            shipper: Mutex::new(shipper),
        })))
    })
    .unwrap_or(std::ptr::null_mut())
}

/// # Safety
/// `shipper` is NULL or came from [`hsm_logs_shipper_open`].
#[no_mangle]
pub unsafe extern "C" fn hsm_logs_shipper_due(shipper: *mut HsmShipper) -> i32 {
    let Some(handle) = shipper.as_ref() else {
        return 0;
    };
    catch_unwind(AssertUnwindSafe(|| {
        i32::from(handle.lock().due(Instant::now()))
    }))
    .unwrap_or(0)
}

/// `round_json`, as the header describes it.
#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct RoundJson {
    #[serde(default)]
    served: Vec<ServedJson>,
    #[serde(default)]
    complete: bool,
    #[serde(default)]
    answers: Vec<KeyAnswerJson>,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct ServedJson {
    line: usize,
    product: String,
}

/// # Safety
/// `shipper` came from [`hsm_logs_shipper_open`]; `round_json` is a NUL-terminated string;
/// `file_bytes` points at `file_length` bytes (NULL with 0: an empty file); `own_key` is NULL or a
/// NUL-terminated string; `error` is NULL or writable.
#[no_mangle]
pub unsafe extern "C" fn hsm_logs_shipper_round(
    shipper: *mut HsmShipper,
    round_json: *const c_char,
    file_bytes: *const c_char,
    file_length: usize,
    own_key: *const c_char,
    error: *mut *mut c_char,
) -> *mut c_char {
    guarded(error, || {
        let handle = shipper.as_ref().ok_or("shipper is NULL")?;
        let input: RoundJson = serde_json::from_str(text(round_json, "round_json")?)
            .map_err(|e| format!("round_json: {e}"))?;
        let own_key = optional(own_key, "own_key")?;
        // The keys are the file's, by line: the JSON never holds one.
        let parsed = product_keys::parse_bytes(bytes(file_bytes, file_length)?, own_key);
        let mut others: Vec<product_keys::Key> = parsed.keys;
        let mut served = Vec::new();
        let mut answers = VecDeque::new();
        for wanted in input.served {
            let Some(at) = others.iter().position(|key| key.line() == wanted.line) else {
                continue;
            };
            served.push(ServedKey {
                key: others.remove(at),
                product: wanted.product,
            });
            answers.push_back(answer_for(&input.answers, wanted.line));
        }
        // What the server says of one product is quoted without any key the agent holds.
        let keys: Vec<&str> = served
            .iter()
            .map(|s| s.key.expose())
            .chain(others.iter().map(product_keys::Key::expose))
            .chain(own_key)
            .collect();
        let mut log = Vec::new();
        let mut shipper = handle.lock();
        *shipper.fetch_mut().0.borrow_mut() = answers;
        let handed = shipper.round(
            &served,
            &keys,
            input.complete,
            Instant::now(),
            &mut |level, text| {
                let level = match level {
                    LogLevel::Info => "info",
                    LogLevel::Warn => "warn",
                };
                log.push(json!({"level": level, "text": text}));
            },
        );
        // Whatever the round did not ask for is dropped with it.
        shipper.fetch_mut().0.borrow_mut().clear();
        Ok(into_c(json!({"handed": handed, "log": log}).to_string()))
    })
    .unwrap_or(std::ptr::null_mut())
}

/// `report_json` of [`hsm_logs_shipper_report`]: what `hsm_logs_product_keys_report` returned.
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ReportJson {
    value: String,
    #[serde(default)]
    error: bool,
}

/// # Safety
/// `shipper` came from [`hsm_logs_shipper_open`]; `report_json` is a NUL-terminated string;
/// `status_json` is NULL or a NUL-terminated string; `error` is NULL or writable.
#[no_mangle]
pub unsafe extern "C" fn hsm_logs_shipper_report(
    shipper: *mut HsmShipper,
    report_json: *const c_char,
    status_json: *const c_char,
    error: *mut *mut c_char,
) -> *mut c_char {
    guarded(error, || {
        let handle = shipper.as_ref().ok_or("shipper is NULL")?;
        let input: ReportJson = serde_json::from_str(text(report_json, "report_json")?)
            .map_err(|e| format!("report_json: {e}"))?;
        let status = match optional(status_json, "status_json")? {
            Some(text) => Some(Status::parse(text)?),
            None => None,
        };
        let states = handle.lock().states(status.as_ref());
        let report = product_keys::with_products(
            product_keys::Report {
                value: input.value,
                error: input.error,
                retry_soon: false,
            },
            &states,
        );
        Ok(into_c(
            json!({"value": report.value, "error": report.error}).to_string(),
        ))
    })
    .unwrap_or(std::ptr::null_mut())
}

/// # Safety
/// `shipper` is NULL or came from [`hsm_logs_shipper_open`] and is not used by any thread
/// afterwards.
#[no_mangle]
pub unsafe extern "C" fn hsm_logs_shipper_close(shipper: *mut HsmShipper) {
    if !shipper.is_null() {
        let _ = catch_unwind(AssertUnwindSafe(|| drop(Box::from_raw(shipper))));
    }
}

/// # Safety
/// `error` is NULL or writable.
#[no_mangle]
pub unsafe extern "C" fn hsm_logs_sensor_table(error: *mut *mut c_char) -> *mut c_char {
    guarded(error, || Ok(into_c(sensors::table(&WINDOWS).to_string())))
        .unwrap_or(std::ptr::null_mut())
}

/// # Safety
/// `text` is NULL or a string this library returned, not freed yet.
#[no_mangle]
pub unsafe extern "C" fn hsm_logs_free(text: *mut c_char) {
    if !text.is_null() {
        // Overwritten before it is freed: some answers hold a product's access key (#2118 part 6a).
        let _ = catch_unwind(AssertUnwindSafe(|| {
            let mut bytes = CString::from_raw(text).into_bytes();
            for byte in bytes.iter_mut() {
                std::ptr::write_volatile(byte, 0);
            }
        }));
    }
}

/// # Safety
/// `logs` is NULL or came from [`hsm_logs_open`]. During a pass on it (a callback closing it, or
/// another thread) the close is left to that pass, which frees the agent when it returns.
#[no_mangle]
pub unsafe extern "C" fn hsm_logs_close(logs: *mut HsmLogs) {
    let Some(handle) = logs.as_ref() else {
        return;
    };
    let mut state = handle.state.load(Ordering::Acquire);
    loop {
        let next = match state {
            IDLE => CLOSED,
            BUSY => BUSY_CLOSE,
            // Closed, or already left to the running pass.
            _ => return,
        };
        match handle
            .state
            .compare_exchange(state, next, Ordering::AcqRel, Ordering::Acquire)
        {
            Ok(_) => {
                if next == CLOSED {
                    // SAFETY: this close moved IDLE -> CLOSED: no pass holds the agent, and none
                    // can take it any more.
                    handle.free_agent();
                }
                return;
            }
            Err(now) => state = now,
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use hsm_linux_probe_logs::additional;
    use hsm_linux_probe_logs::win::service::{
        ServiceState, ERROR_SIZE, START_AUTOMATIC, START_DISABLED, START_MANUAL,
    };
    use std::ffi::c_void;
    use std::mem::{align_of, offset_of, size_of};

    fn take(text: *mut c_char) -> String {
        assert!(!text.is_null());
        // SAFETY: a string the library returned.
        let owned = unsafe { CStr::from_ptr(text) }
            .to_str()
            .unwrap()
            .to_string();
        unsafe { hsm_logs_free(text) };
        owned
    }

    fn number(text: &str) -> usize {
        text.parse().unwrap()
    }

    #[test]
    fn the_rust_mirrors_have_the_headers_layout() {
        assert_eq!(
            size_of::<ServiceState>(),
            number(env!("HSM_ABI_HSM_LOGS_SERVICE_STATE_T_SIZE"))
        );
        assert_eq!(
            align_of::<ServiceState>(),
            number(env!("HSM_ABI_HSM_LOGS_SERVICE_STATE_T_ALIGN"))
        );
        assert_eq!(
            offset_of!(ServiceState, exists),
            number(env!("HSM_ABI_HSM_LOGS_SERVICE_STATE_T_EXISTS"))
        );
        assert_eq!(
            offset_of!(ServiceState, running),
            number(env!("HSM_ABI_HSM_LOGS_SERVICE_STATE_T_RUNNING"))
        );
        assert_eq!(
            offset_of!(ServiceState, start_type),
            number(env!("HSM_ABI_HSM_LOGS_SERVICE_STATE_T_START_TYPE"))
        );
        assert_eq!(
            size_of::<HostCallbacks>(),
            number(env!("HSM_ABI_HSM_LOGS_HOST_T_SIZE"))
        );
        assert_eq!(
            align_of::<HostCallbacks>(),
            number(env!("HSM_ABI_HSM_LOGS_HOST_T_ALIGN"))
        );
        assert_eq!(
            offset_of!(HostCallbacks, context),
            number(env!("HSM_ABI_HSM_LOGS_HOST_T_CONTEXT"))
        );
        assert_eq!(
            offset_of!(HostCallbacks, query_state),
            number(env!("HSM_ABI_HSM_LOGS_HOST_T_QUERY_STATE"))
        );
        assert_eq!(
            offset_of!(HostCallbacks, start),
            number(env!("HSM_ABI_HSM_LOGS_HOST_T_START"))
        );
        assert_eq!(
            offset_of!(HostCallbacks, stop),
            number(env!("HSM_ABI_HSM_LOGS_HOST_T_STOP"))
        );
        assert_eq!(
            offset_of!(HostCallbacks, set_start_type),
            number(env!("HSM_ABI_HSM_LOGS_HOST_T_SET_START_TYPE"))
        );
        assert_eq!(
            offset_of!(HostCallbacks, restart),
            number(env!("HSM_ABI_HSM_LOGS_HOST_T_RESTART"))
        );
        assert_eq!(
            START_AUTOMATIC as usize,
            number(env!("HSM_ABI_HSM_LOGS_START_AUTOMATIC"))
        );
        assert_eq!(
            START_MANUAL as usize,
            number(env!("HSM_ABI_HSM_LOGS_START_MANUAL"))
        );
        assert_eq!(
            START_DISABLED as usize,
            number(env!("HSM_ABI_HSM_LOGS_START_DISABLED"))
        );
        assert_eq!(ERROR_SIZE, number(env!("HSM_ABI_HSM_LOGS_ERROR_SIZE")));
    }

    unsafe extern "C" fn query(
        _: *mut c_void,
        state: *mut ServiceState,
        _: *mut c_char,
        _: usize,
    ) -> i32 {
        *state = ServiceState {
            exists: 1,
            running: 0,
            start_type: START_MANUAL,
        };
        0
    }

    unsafe extern "C" fn action(_: *mut c_void, _: *mut c_char, _: usize) -> i32 {
        0
    }

    unsafe extern "C" fn set_start(_: *mut c_void, _: i32, _: *mut c_char, _: usize) -> i32 {
        0
    }

    fn host() -> HostCallbacks {
        HostCallbacks {
            context: std::ptr::null_mut(),
            query_state: Some(query),
            start: Some(action),
            stop: Some(action),
            set_start_type: Some(set_start),
            restart: Some(action),
        }
    }

    /// A fresh folder under the long name of %TEMP% (a layout refuses 8.3 names).
    fn scratch(name: &str) -> std::path::PathBuf {
        let base = std::fs::canonicalize(std::env::temp_dir()).unwrap();
        let base = base.display().to_string();
        let base = std::path::PathBuf::from(base.strip_prefix(r"\\?\").unwrap_or(&base));
        let dir = base.join(format!("hsm-logs-ffi-{name}-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        dir
    }

    fn open(dir: &Path) -> *mut HsmLogs {
        open_with(dir, host())
    }

    fn open_with(dir: &Path, host: HostCallbacks) -> *mut HsmLogs {
        let layout = json!({
            "programData": dir.join("pd").display().to_string(),
            "stateDir": dir.join("state").display().to_string(),
            "vectorBin": dir.join("vector.exe").display().to_string(),
        })
        .to_string();
        let layout = CString::new(layout).unwrap();
        let mut error = std::ptr::null_mut();
        let logs = unsafe { hsm_logs_open(layout.as_ptr(), &host, &mut error) };
        assert!(error.is_null(), "{}", take(error));
        assert!(!logs.is_null());
        logs
    }

    #[test]
    fn a_panic_inside_a_pass_comes_back_as_an_error_and_the_handle_keeps_working() {
        let dir = scratch("panic");
        let logs = open(&dir);
        let handover = CString::new(dir.join("handover.json").display().to_string()).unwrap();
        let mut error = std::ptr::null_mut();

        PANIC_IN_PASS.with(|flag| flag.set(true));
        let status = unsafe { hsm_logs_pass(logs, handover.as_ptr(), 1, &mut error) };
        assert!(status.is_null());
        assert_eq!(
            take(error),
            "product logs: internal error (panic: injected)"
        );

        // The next pass runs: nothing handed over yet, and the fake HsmVector is stopped.
        let status = take(unsafe { hsm_logs_pass(logs, handover.as_ptr(), 2, &mut error) });
        assert!(error.is_null());
        let status = Status::parse(&status).unwrap();
        assert_eq!(status.wall_ms, 2);
        assert!(status.configuration.is_none(), "{status:?}");
        assert!(!status.vector.running, "{status:?}");
        unsafe { hsm_logs_close(logs) };
    }

    #[test]
    fn bad_arguments_are_errors() {
        let mut error = std::ptr::null_mut();
        let host = host();
        let logs = unsafe { hsm_logs_open(std::ptr::null(), &host, &mut error) };
        assert!(logs.is_null());
        assert_eq!(take(error), "layout_json is NULL");

        let layout = CString::new(
            r#"{"programData": "C:\\PROGRA~3", "stateDir": "C:\\x", "vectorBin": "C:\\v.exe"}"#,
        )
        .unwrap();
        let logs = unsafe { hsm_logs_open(layout.as_ptr(), &host, &mut error) };
        assert!(logs.is_null());
        assert!(take(error).contains("PROGRA~3"));

        let layout = CString::new(r#"{"programData": "C:\\ProgramData", "stateDir": "C:\\x", "vectorBin": "C:\\v.exe", "other": 1}"#).unwrap();
        assert!(unsafe { hsm_logs_open(layout.as_ptr(), &host, &mut error) }.is_null());
        assert!(take(error).contains("unknown field"));

        let mut missing = host;
        missing.stop = None;
        let layout = CString::new(
            r#"{"programData": "C:\\ProgramData", "stateDir": "C:\\x", "vectorBin": "C:\\v.exe"}"#,
        )
        .unwrap();
        assert!(unsafe { hsm_logs_open(layout.as_ptr(), &missing, &mut error) }.is_null());
        assert!(take(error).contains("every callback"));

        let empty = CString::new("C:\\x").unwrap();
        assert!(
            unsafe { hsm_logs_pass(std::ptr::null_mut(), empty.as_ptr(), 0, &mut error) }.is_null()
        );
        assert_eq!(take(error), "logs is NULL");
        // A NULL error pointer is allowed; NULLs are ignored by free and close.
        assert!(unsafe {
            hsm_logs_readings(
                std::ptr::null(),
                std::ptr::null(),
                std::ptr::null(),
                std::ptr::null_mut(),
            )
        }
        .is_null());
        unsafe {
            hsm_logs_free(std::ptr::null_mut());
            hsm_logs_close(std::ptr::null_mut());
        }
    }

    #[test]
    fn readings_follow_the_status_and_the_delivery() {
        let mut status = Status::new(10, 20);
        status.vector.running = true;
        status.vector.errors_total = 7;
        status.undelivered_deleted_total = 2;
        status.last_undelivered_deleted = Some("deleted undelivered C:\\x.log".into());
        let mut previous = status.clone();
        previous.vector.errors_total = 4;
        previous.undelivered_deleted_total = 1;
        let status_json = CString::new(status.render()).unwrap();
        let previous_json = CString::new(previous.render()).unwrap();
        let delivery = CString::new(
            r#"{"wanted": "rules-8", "handedOver": {"version": "rules-7", "atMonoNs": 5}, "problem": "the server refused: 403"}"#,
        )
        .unwrap();
        let mut error = std::ptr::null_mut();
        let values = take(unsafe {
            hsm_logs_readings(
                status_json.as_ptr(),
                previous_json.as_ptr(),
                delivery.as_ptr(),
                &mut error,
            )
        });
        let values: Value = serde_json::from_str(&values).unwrap();
        let by_path = |name: &str| {
            values
                .as_array()
                .unwrap()
                .iter()
                .find(|value| value["path"] == sensors::path(name))
                .cloned()
        };
        assert_eq!(by_path(sensors::RUNNING).unwrap()["value"], true);
        assert_eq!(by_path(sensors::ERRORS).unwrap()["value"], 3);
        let deleted = by_path(sensors::UNDELIVERED_FILES_DELETED).unwrap();
        assert_eq!(
            (&deleted["value"], &deleted["status"], &deleted["comment"]),
            (
                &json!(1),
                &json!("error"),
                &json!("deleted undelivered C:\\x.log")
            )
        );
        // Nothing Vector does not read: 0, Ok, no comment (#2101).
        let not_read = by_path(sensors::NOT_READ).unwrap();
        assert_eq!(
            (&not_read["value"], &not_read["status"]),
            (&json!(0), &json!("ok"))
        );
        assert!(not_read.get("comment").is_none());
        let configuration = by_path(sensors::CONFIGURATION).unwrap();
        assert_eq!(configuration["status"], "error");
        assert_eq!(
            configuration["value"],
            "rules-8 not fully applied: the server refused: 403; nothing is in effect"
        );
        assert!(configuration.get("comment").is_none());
        // The `local` folder's line is the comment of Configuration (#2118 part 8).
        let mut local = status.clone();
        local.local = Some(hsm_linux_probe_logs::status::LocalStatus::valid(1));
        let local_json = CString::new(local.render()).unwrap();
        let values = take(unsafe {
            hsm_logs_readings(
                local_json.as_ptr(),
                std::ptr::null(),
                delivery.as_ptr(),
                &mut error,
            )
        });
        let values: Value = serde_json::from_str(&values).unwrap();
        let configuration = values
            .as_array()
            .unwrap()
            .iter()
            .find(|value| value["path"] == sensors::path(sensors::CONFIGURATION))
            .unwrap();
        assert_eq!(
            configuration["comment"],
            "Local Vector config on this host: 1 file, valid. Not managed by HSM."
        );
        // Both lag sensors are Ok without a comment while the survey sees every file, and
        // Error with why when it does not.
        for name in [sensors::UNDELIVERED_BYTES, sensors::OLDEST_UNDELIVERED] {
            let lag = by_path(name).unwrap();
            assert_eq!(lag["status"], "ok", "{name}");
            assert!(lag.get("comment").is_none(), "{name}");
        }
        // A source Vector failed to read is counted and named, still Ok: the alert tells.
        let mut failing = status.clone();
        failing.not_read = vec![hsm_linux_probe_logs::status::NotRead {
            source: "src-app".into(),
            container: None,
            detail: "Vector reported 3 read errors for it since the last pass (globbing x3)".into(),
        }];
        let failing_json = CString::new(failing.render()).unwrap();
        let values: Value = serde_json::from_str(&take(unsafe {
            hsm_logs_readings(
                failing_json.as_ptr(),
                std::ptr::null(),
                std::ptr::null(),
                &mut error,
            )
        }))
        .unwrap();
        let not_read = values
            .as_array()
            .unwrap()
            .iter()
            .find(|value| value["path"] == sensors::path(sensors::NOT_READ))
            .unwrap();
        assert_eq!(
            (&not_read["value"], &not_read["status"], &not_read["comment"]),
            (
                &json!(1),
                &json!("ok"),
                &json!("src-app: Vector reported 3 read errors for it since the last pass (globbing x3)")
            )
        );
        let mut blind = status.clone();
        blind.lag.incomplete = Some("C:\\logs\\app: access denied".into());
        let blind_json = CString::new(blind.render()).unwrap();
        let values = take(unsafe {
            hsm_logs_readings(
                blind_json.as_ptr(),
                std::ptr::null(),
                std::ptr::null(),
                &mut error,
            )
        });
        let values: Value = serde_json::from_str(&values).unwrap();
        for name in [sensors::UNDELIVERED_BYTES, sensors::OLDEST_UNDELIVERED] {
            let lag = values
                .as_array()
                .unwrap()
                .iter()
                .find(|value| value["path"] == sensors::path(name))
                .unwrap();
            assert_eq!(lag["status"], "error", "{name}");
            assert_eq!(
                lag["comment"],
                "survey incomplete, counts only the files it could see: C:\\logs\\app: access denied",
                "{name}"
            );
        }
        // The first status has no counters yet.
        let values = take(unsafe {
            hsm_logs_readings(
                status_json.as_ptr(),
                std::ptr::null(),
                std::ptr::null(),
                &mut error,
            )
        });
        assert!(!values.contains(&sensors::path(sensors::ERRORS)));
        // The table is the golden one.
        let table = take(unsafe { hsm_logs_sensor_table(&mut error) });
        assert_eq!(
            serde_json::from_str::<Value>(&table).unwrap(),
            sensors::table(&WINDOWS)
        );
    }

    /// The agent checks what it fetched the way a pass reads it, before it hands it over.
    #[test]
    fn a_host_configuration_is_checked_as_a_pass_reads_it() {
        let check = |text: &str| {
            let text = CString::new(text).unwrap();
            let mut error = std::ptr::null_mut();
            let version = unsafe { hsm_logs_host_configuration_version(text.as_ptr(), &mut error) };
            if version.is_null() {
                Err(take(error))
            } else {
                assert!(error.is_null());
                Ok(take(version))
            }
        };
        // What the agent hands over for `log-configuration:none`: the empty configuration.
        assert_eq!(check(r#"{"version":"none"}"#).unwrap(), "none");
        let golden = std::fs::read_to_string(
            Path::new(env!("CARGO_MANIFEST_DIR"))
                .join("../../../tests/contracts/product-logs/host-configuration.windows.json"),
        )
        .unwrap();
        let version = HostConfiguration::parse(&golden).unwrap().version;
        assert_eq!(check(&golden).unwrap(), version);
        assert!(check("{").unwrap_err().contains("not a host configuration"));
        assert!(check(r#"{"version":"1","other":2}"#)
            .unwrap_err()
            .contains("unknown field"));
        let mut error = std::ptr::null_mut();
        assert!(
            unsafe { hsm_logs_host_configuration_version(std::ptr::null(), &mut error) }.is_null()
        );
        assert_eq!(take(error), "configuration is NULL");
    }

    /// What the re-entering callback did: the host's context.
    struct Reentry {
        logs: *mut HsmLogs,
        handover: CString,
        close: bool,
        entered: bool,
        inner: Option<Result<String, String>>,
        /// Handles freed on this thread right after the callback's close.
        drops_at_close: Option<usize>,
    }

    /// `query_state` that calls back into the library on the handle in the middle of its pass.
    unsafe extern "C" fn reentering_query(
        context: *mut c_void,
        state: *mut ServiceState,
        _: *mut c_char,
        _: usize,
    ) -> i32 {
        let reentry = &mut *(context as *mut Reentry);
        *state = ServiceState {
            exists: 1,
            running: 0,
            start_type: START_MANUAL,
        };
        if reentry.entered {
            return 0;
        }
        reentry.entered = true;
        if reentry.close {
            hsm_logs_close(reentry.logs);
            reentry.drops_at_close = Some((*reentry.logs).freed.load(Ordering::SeqCst));
            return 0;
        }
        let mut error = std::ptr::null_mut();
        let status = hsm_logs_pass(reentry.logs, reentry.handover.as_ptr(), 3, &mut error);
        reentry.inner = Some(if status.is_null() {
            Err(take(error))
        } else {
            Ok(take(status))
        });
        0
    }

    fn reentering(dir: &Path, close: bool) -> Box<Reentry> {
        let mut reentry = Box::new(Reentry {
            logs: std::ptr::null_mut(),
            handover: CString::new(dir.join("handover.json").display().to_string()).unwrap(),
            close,
            entered: false,
            inner: None,
            drops_at_close: None,
        });
        let mut host = host();
        host.context = &mut *reentry as *mut Reentry as *mut c_void;
        host.query_state = Some(reentering_query);
        reentry.logs = open_with(dir, host);
        reentry
    }

    /// A callback that calls `hsm_logs_pass` on the handle in a pass gets an error, and the
    /// outer pass goes on.
    /// `hsm-agent --allow-logs-folder` edits the policy through the core's edit (#2118 part 7).
    #[test]
    fn allowing_a_folder_answers_the_new_policy_or_the_root_that_covers_it() {
        let call = |policy: &str, folder: &str| -> Result<Value, String> {
            let policy = CString::new(policy).unwrap();
            let program_data = CString::new(r"C:\ProgramData").unwrap();
            let folder = CString::new(folder).unwrap();
            let mut error: *mut c_char = std::ptr::null_mut();
            // SAFETY: NUL-terminated strings and a writable error.
            let answer = unsafe {
                hsm_logs_allow_read_root(
                    policy.as_ptr(),
                    program_data.as_ptr(),
                    folder.as_ptr(),
                    &mut error,
                )
            };
            if answer.is_null() {
                Err(take(error))
            } else {
                assert!(error.is_null());
                Ok(serde_json::from_str(&take(answer)).unwrap())
            }
        };
        let added = call(r#"{"sinkHosts": ["logs.example.com"]}"#, r"D:\Logs\Billing").unwrap();
        assert_eq!(added["added"], true);
        assert_eq!(added["folder"], r"D:\Logs\Billing");
        let policy = added["policy"].as_str().unwrap();
        assert!(
            policy.contains(r#""readRoots": ["C:\\ProgramData\\HSM\\logs","D:\\Logs\\Billing"]"#),
            "{policy}"
        );
        assert!(
            policy.contains(r#""sinkHosts": ["logs.example.com"]"#),
            "{policy}"
        );
        let covered = call(policy, r"d:\logs\billing\api").unwrap();
        assert_eq!(covered["added"], false);
        assert_eq!(covered["coveredBy"], r"D:\Logs\Billing");
        let error = call("{}", r"Logs\Billing").unwrap_err();
        assert!(error.contains("not an absolute folder"), "{error}");
        let error = call(r#"{"journaldUnits": []}"#, r"D:\Logs").unwrap_err();
        assert!(error.contains("fix the file first"), "{error}");
    }

    /// The keys of other products (#2118 part 6a) over the C ABI: parsed, reported and added by the
    /// shared code, and no message names a key: not even another key of the file, or the agent's
    /// own, that the server's answer for one key carries (#2118 part 6c).
    #[test]
    fn product_keys_are_parsed_reported_and_added_without_a_key_in_any_message() {
        const A: &str = "0f8fad5b-d9cb-469f-a165-70867728950e";
        const B: &str = "2c1d7e4a-9b3f-4e8d-a1c2-5f6e7d8c9b0a";
        const OWN: &str = "1b4e28ba-2fa1-11d2-883f-0016d3cca427";
        let file = format!("{A}\n{B}\nnot a key\n{OWN}\n");
        let own = CString::new(OWN).unwrap();
        let mut error: *mut c_char = std::ptr::null_mut();

        // SAFETY: the bytes of `file`, NUL-terminated strings, a writable error.
        let parsed = unsafe {
            hsm_logs_product_keys_parse(
                file.as_ptr() as *const c_char,
                file.len(),
                own.as_ptr(),
                &mut error,
            )
        };
        assert!(error.is_null());
        let parsed: Value = serde_json::from_str(&take(parsed)).unwrap();
        assert_eq!(
            parsed,
            json!({"keys": [{"line": 1, "key": A}, {"line": 2, "key": B}]})
        );

        let input = CString::new(
            json!({"file": r"C:\ProgramData\HSM Agent\product-keys.txt",
                   "answers": [
                       {"line": 1, "status": 403, "body": format!("AccessKey {A} is blocked.")},
                       {"line": 2, "status": 200,
                        "body": json!({"product": format!("Gateway {A} {OWN}"), "canSendLogs": true}).to_string()}
                   ]})
            .to_string(),
        )
        .unwrap();
        // SAFETY: as above.
        let report = unsafe {
            hsm_logs_product_keys_report(
                input.as_ptr(),
                file.as_ptr() as *const c_char,
                file.len(),
                own.as_ptr(),
                &mut error,
            )
        };
        assert!(error.is_null());
        let report: Value = serde_json::from_str(&take(report)).unwrap();
        let value = report["value"].as_str().unwrap();
        assert!(
            value.starts_with(
                r"serves also: Gateway <key> <key>; a key in C:\ProgramData\HSM Agent\product-keys.txt line 1: the server refuses this key: AccessKey <key> is blocked."
            ),
            "{value}"
        );
        assert!(value.contains("line 3: not an access key"), "{value}");
        assert!(
            value.contains("line 4: this agent's own access key"),
            "{value}"
        );
        assert_eq!(report["error"], true);
        assert!(
            !value.contains(&A[..8]) && !value.contains(&B[..8]) && !value.contains(&OWN[..8]),
            "{value}"
        );

        let key = CString::new("7C9E6679-7425-40DE-944B-E07FC1F90AE7").unwrap();
        // SAFETY: as above.
        let added = unsafe {
            hsm_logs_product_keys_add(
                file.as_ptr() as *const c_char,
                file.len(),
                key.as_ptr(),
                own.as_ptr(),
                &mut error,
            )
        };
        let added: Value = serde_json::from_str(&take(added)).unwrap();
        assert_eq!(added["added"], true);
        assert_eq!(added["line"], 5);
        assert_eq!(
            added["text"],
            format!("{file}7c9e6679-7425-40de-944b-e07fc1f90ae7\n")
        );
        // SAFETY: as above.
        let refused = unsafe {
            hsm_logs_product_keys_add(std::ptr::null(), 0, own.as_ptr(), own.as_ptr(), &mut error)
        };
        assert!(refused.is_null());
        let message = take(error);
        assert!(
            message.contains("own access key") && !message.contains(&OWN[..8]),
            "{message}"
        );
    }

    /// The other products' rounds over the C ABI (#2118 part 6c-2): the served products come from
    /// the key report by line, the answers the agent fetched go in by line, the handover is
    /// written beside the own one, and the report names what became of each product; no text
    /// names a key, and the round's JSON holds none.
    #[test]
    fn other_products_are_fetched_handed_over_and_reported_without_a_key() {
        const A: &str = "0f8fad5b-d9cb-469f-a165-70867728950e";
        const B: &str = "7c9e6679-7425-40de-944b-e07fc1f90ae7";
        const OWN: &str = "1b4e28ba-2fa1-11d2-883f-0016d3cca427";
        let tagged = |tag: &str, version: &str| {
            format!(
                r#"{{"version":"{version}","files":[{{"name":"{tag}-source-app.json","version":"r1","spec":{{"sources":{{"{tag}-src-app":{{"type":"file","include":["C:\\ProgramData\\HSM\\logs\\a\\*.log"],"maxLineBytes":102400}}}}}}}}],"secrets":{{"{tag}.short_user":"u","{tag}.short_password":"not-a-real-password"}},"knownSources":["{tag}-src-old"]}}"#
            )
        };
        let dir = scratch("shipper");
        let file = format!("{A}\n{B}\n");
        let own = CString::new(OWN).unwrap();
        let mut error: *mut c_char = std::ptr::null_mut();

        // The key check: both serve, by line.
        let input = CString::new(
            json!({"file": "product-keys.txt", "answers": [
                {"line": 1, "status": 200, "body": json!({"product": "Billing", "canSendLogs": true}).to_string()},
                {"line": 2, "status": 200, "body": json!({"product": "Gateway", "canSendLogs": true}).to_string()}
            ]})
            .to_string(),
        )
        .unwrap();
        // SAFETY: NUL-terminated strings, the bytes of `file`, a writable error.
        let report = take(unsafe {
            hsm_logs_product_keys_report(
                input.as_ptr(),
                file.as_ptr() as *const c_char,
                file.len(),
                own.as_ptr(),
                &mut error,
            )
        });
        let report: Value = serde_json::from_str(&report).unwrap();
        assert_eq!(
            report["served"],
            json!([{"line": 1, "product": "Billing"}, {"line": 2, "product": "Gateway"}])
        );
        assert_eq!(report["complete"], true);

        let handover_dir = CString::new(dir.display().to_string()).unwrap();
        // SAFETY: as above.
        let shipper = unsafe { hsm_logs_shipper_open(handover_dir.as_ptr(), &mut error) };
        assert!(!shipper.is_null() && error.is_null());
        assert_eq!(
            unsafe { hsm_logs_shipper_due(shipper) },
            1,
            "the first at once"
        );
        let round = |answers: Value| {
            let input = CString::new(
                json!({"served": report["served"], "complete": true, "answers": answers})
                    .to_string(),
            )
            .unwrap();
            let mut error: *mut c_char = std::ptr::null_mut();
            // SAFETY: as above.
            let out = take(unsafe {
                hsm_logs_shipper_round(
                    shipper,
                    input.as_ptr(),
                    file.as_ptr() as *const c_char,
                    file.len(),
                    own.as_ptr(),
                    &mut error,
                )
            });
            serde_json::from_str::<Value>(&out).unwrap()
        };
        let report_of = |status: Option<&Status>| {
            let input = CString::new(report.to_string()).unwrap();
            let status = status.map(|s| CString::new(s.render()).unwrap());
            let mut error: *mut c_char = std::ptr::null_mut();
            // SAFETY: as above.
            let out = take(unsafe {
                hsm_logs_shipper_report(
                    shipper,
                    input.as_ptr(),
                    status.as_ref().map_or(std::ptr::null(), |s| s.as_ptr()),
                    &mut error,
                )
            });
            serde_json::from_str::<Value>(&out).unwrap()
        };

        let out = round(json!([
            {"line": 2, "status": 200, "body": tagged("p0000000b", "vb1")},
            {"line": 1, "status": 200, "body": tagged("p0000000a", "va1")}
        ]));
        assert_eq!(out["handed"], true);
        assert_eq!(out["log"].as_array().unwrap().len(), 2, "{out}");
        assert_eq!(
            unsafe { hsm_logs_shipper_due(shipper) },
            0,
            "the next in a minute"
        );
        let written = std::fs::read_to_string(dir.join(additional::FILE_NAME)).unwrap();
        let handover = additional::parse(&written).unwrap();
        let taken: Vec<_> = handover
            .products
            .iter()
            .map(|p| (p.tag.as_str(), p.product.as_str()))
            .collect();
        assert_eq!(taken, [("p0000000a", "Billing"), ("p0000000b", "Gateway")]);
        assert_eq!(
            win_agent::read_additional(&dir.join(additional::FILE_NAME))
                .unwrap()
                .unwrap(),
            handover,
            "a pass reads it as written"
        );
        let mut status = Status::new(1, 2);
        status.additional.insert(
            "p0000000a".into(),
            hsm_linux_probe_logs::status::AdditionalStatus {
                product: "Billing".into(),
                version: Some("va1".into()),
                complete: true,
                problem: None,
            },
        );
        let reported = report_of(Some(&status));
        assert_eq!(
            reported["value"],
            "serves also: Billing, Gateway; Billing: applied va1; Gateway: vb1 handed over to the helper"
        );
        assert_eq!(reported["error"], false);

        // Gateway's key is refused now, Billing's fetch fails: Billing stays, Gateway goes.
        let out = round(json!([
            {"line": 1, "error": format!("cannot connect with {A} and {OWN}")},
            {"line": 2, "status": 403, "body": format!("\"AccessKey {B} is blocked.\"")}
        ]));
        assert_eq!(out["handed"], true);
        let handover =
            additional::parse(&std::fs::read_to_string(dir.join(additional::FILE_NAME)).unwrap())
                .unwrap();
        assert_eq!(handover.products.len(), 1);
        assert_eq!(handover.products[0].tag, "p0000000a");
        let reported = report_of(None);
        let value = reported["value"].as_str().unwrap();
        assert_eq!(
            value,
            "serves also: Billing, Gateway; Billing: not fetched: cannot connect with <key> and \
             <key>; va1 stays in effect; Gateway: the server refuses the key (403): AccessKey \
             <key> is blocked.; not shipped"
        );
        assert_eq!(reported["error"], true);
        for key in [A, B, OWN] {
            assert!(!value.contains(&key[..8]), "{value}");
            assert!(!out.to_string().contains(&key[..8]), "{out}");
        }

        // An answer that is not UTF-8 is refused as on Linux; what is in effect stays.
        let out = round(json!([
            {"line": 1, "status": 200, "bodyHex": "7bff7d"},
            {"line": 2, "status": 401, "body": ""}
        ]));
        assert_eq!(out["handed"], false, "{out}");
        let reported = report_of(None);
        assert!(
            reported["value"].as_str().unwrap().contains(
                "Billing: not fetched: the server's answer is refused: not UTF-8 text; va1 stays in effect"
            ),
            "{reported}"
        );

        // Billing has nothing to send, then no product is served: the handover goes.
        round(json!([{"line": 1, "status": 404, "body": ""}]));
        let gone = CString::new(json!({"served": [], "complete": true}).to_string()).unwrap();
        // SAFETY: as above.
        let out = take(unsafe {
            hsm_logs_shipper_round(
                shipper,
                gone.as_ptr(),
                file.as_ptr() as *const c_char,
                file.len(),
                own.as_ptr(),
                &mut error,
            )
        });
        assert!(out.contains("\"handed\":true"), "{out}");
        assert!(!dir.join(additional::FILE_NAME).exists());
        // SAFETY: from open; closed once.
        unsafe { hsm_logs_shipper_close(shipper) };
        // NULLs are errors or ignored.
        assert_eq!(unsafe { hsm_logs_shipper_due(std::ptr::null_mut()) }, 0);
        unsafe { hsm_logs_shipper_close(std::ptr::null_mut()) };
        let refused = unsafe {
            hsm_logs_shipper_round(
                std::ptr::null_mut(),
                gone.as_ptr(),
                std::ptr::null(),
                0,
                std::ptr::null(),
                &mut error,
            )
        };
        assert!(refused.is_null());
        assert_eq!(take(error), "shipper is NULL");
        std::fs::remove_dir_all(&dir).unwrap();
    }

    #[test]
    fn a_pass_re_entered_from_a_callback_is_refused() {
        let dir = scratch("reenter");
        let mut reentry = reentering(&dir, false);
        let handover = reentry.handover.clone();
        let mut error = std::ptr::null_mut();
        let status = unsafe { hsm_logs_pass(reentry.logs, handover.as_ptr(), 1, &mut error) };
        assert!(error.is_null());
        assert_eq!(Status::parse(&take(status)).unwrap().wall_ms, 1);
        match reentry.inner.take() {
            Some(Err(message)) => assert!(message.contains("in a pass"), "{message}"),
            other => panic!("the inner pass ran: {other:?}"),
        }
        // The handle is free again afterwards.
        reentry.entered = true;
        let status = unsafe { hsm_logs_pass(reentry.logs, handover.as_ptr(), 2, &mut error) };
        assert_eq!(Status::parse(&take(status)).unwrap().wall_ms, 2);
        unsafe { hsm_logs_close(reentry.logs) };
    }

    /// A callback that closes the handle in a pass: the close waits for the pass to return,
    /// which then frees the handle.
    #[test]
    fn a_close_from_a_callback_waits_for_the_pass() {
        let dir = scratch("close");
        let reentry = reentering(&dir, true);
        let freed = || unsafe { (*reentry.logs).freed.load(Ordering::SeqCst) };
        let mut error = std::ptr::null_mut();
        let status =
            unsafe { hsm_logs_pass(reentry.logs, reentry.handover.as_ptr(), 1, &mut error) };
        assert!(error.is_null());
        assert_eq!(reentry.drops_at_close, Some(0), "not freed inside the pass");
        assert_eq!(Status::parse(&take(status)).unwrap().wall_ms, 1);
        assert_eq!(freed(), 1, "freed once, after the pass");
        // Closed: a late pass or close is refused or ignored, and frees nothing more.
        let status =
            unsafe { hsm_logs_pass(reentry.logs, reentry.handover.as_ptr(), 2, &mut error) };
        assert!(status.is_null());
        assert!(take(error).contains("closed"));
        unsafe { hsm_logs_close(reentry.logs) };
        assert_eq!(freed(), 1);
    }

    /// A pass on one thread and a close on another, released together, many times: the agent is
    /// freed exactly once, never while a pass holds it, and a pass refused for a close never
    /// touches it. Run in release too (`cargo test --release`), where the window is narrow.
    #[test]
    fn a_pass_and_a_close_on_two_threads_free_the_agent_exactly_once() {
        use std::sync::{Arc, Barrier};
        let dir = scratch("stress");
        let handover = CString::new(dir.join("handover.json").display().to_string()).unwrap();
        // Spins of different lengths on both sides, so each wins some rounds.
        let spin = |n: i64| {
            for _ in 0..n * 200 {
                std::hint::spin_loop();
            }
        };
        let (mut ran, mut refused, mut by_pass) = (0, 0, 0);
        for round in 0..2000 {
            let logs = open(&dir) as usize;
            let barrier = Arc::new(Barrier::new(2));
            let (pass_barrier, pass_handover) = (barrier.clone(), handover.clone());
            let pass = std::thread::spawn(move || {
                pass_barrier.wait();
                spin(round % 5);
                let mut error = std::ptr::null_mut();
                let status = unsafe {
                    hsm_logs_pass(
                        logs as *mut HsmLogs,
                        pass_handover.as_ptr(),
                        round,
                        &mut error,
                    )
                };
                if status.is_null() {
                    Err(take(error))
                } else {
                    Ok(take(status))
                }
            });
            barrier.wait();
            spin(round % 3);
            unsafe { hsm_logs_close(logs as *mut HsmLogs) };
            match pass.join().unwrap() {
                Ok(status) => {
                    assert_eq!(Status::parse(&status).unwrap().wall_ms, round);
                    ran += 1;
                }
                Err(message) => {
                    assert!(message.contains("closed"), "{message}");
                    refused += 1;
                }
            }
            let handle = unsafe { &*(logs as *const HsmLogs) };
            assert_eq!(handle.freed.load(Ordering::SeqCst), 1, "round {round}");
            by_pass += handle.freed_by_pass.load(Ordering::SeqCst);
            assert_eq!(handle.state.load(Ordering::SeqCst), CLOSED);
            assert!(unsafe { (*handle.agent.get()).is_none() });
        }
        eprintln!(
            "passes that ran: {ran} (the close left to the pass: {by_pass}), refused after the \
             close: {refused}"
        );
    }
}
