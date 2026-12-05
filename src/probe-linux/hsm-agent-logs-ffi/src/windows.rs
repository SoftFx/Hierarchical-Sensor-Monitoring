use std::ffi::{c_char, CStr, CString};
use std::panic::{catch_unwind, AssertUnwindSafe};
use std::path::Path;
use std::time::{Instant, SystemTime};

use hsm_linux_probe_logs::sensors::{
    self, source_path, Delivery, HandedOver, Readings, SensorStatus, Wanted, WINDOWS,
};
use hsm_linux_probe_logs::status::Status;
use hsm_linux_probe_logs::win::agent::{Layout, WindowsAgent};
use hsm_linux_probe_logs::win::service::HostCallbacks;
use serde::Deserialize;
use serde_json::{json, Value};

/// `hsm_logs_t`: one host's product logs between passes.
pub struct HsmLogs {
    agent: WindowsAgent,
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
        Ok(Box::into_raw(Box::new(HsmLogs { agent })))
    })
    .unwrap_or(std::ptr::null_mut())
}

#[cfg(test)]
thread_local! {
    /// Tests only: make the next pass panic inside the boundary.
    static PANIC_IN_PASS: std::cell::Cell<bool> = const { std::cell::Cell::new(false) };
}

/// # Safety
/// `logs` came from [`hsm_logs_open`] and is not used by another thread; `handover_path` is a
/// NUL-terminated string; `error` is NULL or writable.
#[no_mangle]
pub unsafe extern "C" fn hsm_logs_pass(
    logs: *mut HsmLogs,
    handover_path: *const c_char,
    wall_ms: i64,
    error: *mut *mut c_char,
) -> *mut c_char {
    guarded(error, || {
        let logs = logs.as_mut().ok_or("logs is NULL")?;
        let handover = text(handover_path, "handover_path")?;
        #[cfg(test)]
        if PANIC_IN_PASS.with(|flag| flag.replace(false)) {
            panic!("injected");
        }
        let status = logs.agent.pass(
            Path::new(handover),
            SystemTime::now(),
            Instant::now(),
            wall_ms,
        );
        Ok(into_c(status.render()))
    })
    .unwrap_or(std::ptr::null_mut())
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
        json!({"path": sensors::path(sensors::UNDELIVERED_BYTES), "type": "int",
               "value": readings.undelivered_bytes, "status": "ok"}),
        json!({"path": sensors::path(sensors::OLDEST_UNDELIVERED), "type": "int",
               "value": readings.oldest_undelivered_secs, "status": "ok"}),
    ];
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
    if let Some((text, status)) = &readings.configuration {
        values.push(
            json!({"path": sensors::path(sensors::CONFIGURATION), "type": "string",
                           "value": text, "status": status_text(*status)}),
        );
    }
    for (id, state, detail) in &readings.sources {
        let mut value = json!({"path": source_path(id), "type": "string", "value": state,
                               "status": status_text(sensors::source_status(state))});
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
        let _ = catch_unwind(AssertUnwindSafe(|| drop(CString::from_raw(text))));
    }
}

/// # Safety
/// `logs` is NULL or came from [`hsm_logs_open`] and is not closed yet.
#[no_mangle]
pub unsafe extern "C" fn hsm_logs_close(logs: *mut HsmLogs) {
    if !logs.is_null() {
        let _ = catch_unwind(AssertUnwindSafe(|| drop(Box::from_raw(logs))));
    }
}

#[cfg(test)]
mod tests {
    use super::*;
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
        let layout = json!({
            "programData": dir.join("pd").display().to_string(),
            "stateDir": dir.join("state").display().to_string(),
            "vectorBin": dir.join("vector.exe").display().to_string(),
        })
        .to_string();
        let layout = CString::new(layout).unwrap();
        let host = host();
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
        let mut previous = status.clone();
        previous.vector.errors_total = 4;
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
        let configuration = by_path(sensors::CONFIGURATION).unwrap();
        assert_eq!(configuration["status"], "error");
        assert_eq!(
            configuration["value"],
            "rules-8 not fully applied: the server refused: 403; nothing is in effect"
        );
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
}
