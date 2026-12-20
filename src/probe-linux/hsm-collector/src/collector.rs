use std::ffi::{CStr, CString};
use std::os::raw::{c_char, c_void};
use std::panic::{catch_unwind, AssertUnwindSafe};
use std::ptr;
use std::sync::Mutex;
use std::time::Duration;

use hsm_collector_sys as sys;

use crate::alert::{AlertBuilder, AlertKind};
use crate::error::{Error, Result};
use crate::options::{
    clamp_millis, clamp_millis_i32, CollectorOptions, CollectorStatus, EnumOption, LogLevel,
    SensorOptions,
};
use crate::sensor::{
    BoolSensor, DoubleBarSensor, DoubleSensor, EnumSensor, IntSensor, RawSensor, StringSensor,
    VersionSensor,
};

/// The built-in sensors a host registers one by one (see [`Collector::add_default_sensor`]).
#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum DefaultSensor {
    /// `.module/Process <name>/Process CPU`
    ProcessCpu,
    /// `.module/Process <name>/Process memory`
    ProcessMemory,
    /// `.module/Process <name>/Process thread count`
    ProcessThreadCount,
}

impl DefaultSensor {
    fn as_raw(self) -> sys::hsm_default_sensor_t {
        match self {
            DefaultSensor::ProcessCpu => sys::HSM_DEFAULT_PROCESS_CPU,
            DefaultSensor::ProcessMemory => sys::HSM_DEFAULT_PROCESS_MEMORY,
            DefaultSensor::ProcessThreadCount => sys::HSM_DEFAULT_PROCESS_THREAD_COUNT,
        }
    }
}

/// The catalog's TCP counter sensors (see [`Collector::network_counter_sensor`]). All three are
/// Int sensors under `.computer/Network/`.
#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum NetworkCounter {
    /// `Connections Established Count`: the current number of established TCP connections.
    ConnectionsEstablished,
    /// `Connection Failures Count`: failed connection attempts since the previous post.
    ConnectionFailures,
    /// `Connections Reset Count`: established connections reset since the previous post.
    ConnectionsReset,
}

impl NetworkCounter {
    fn as_raw(self) -> sys::hsm_default_sensor_t {
        match self {
            NetworkCounter::ConnectionsEstablished => {
                sys::HSM_DEFAULT_NETWORK_CONNECTIONS_ESTABLISHED
            }
            NetworkCounter::ConnectionFailures => sys::HSM_DEFAULT_NETWORK_CONNECTION_FAILURES,
            NetworkCounter::ConnectionsReset => sys::HSM_DEFAULT_NETWORK_CONNECTIONS_RESET,
        }
    }
}

/// Whether this build bound the Linux metric-source factory (#1414). See
/// [`Collector::install_linux_metric_sources`].
pub const LINUX_METRIC_SOURCES_AVAILABLE: bool = sys::HAS_LINUX_METRIC_SOURCES;

type LogSink = Box<dyn Fn(LogLevel, &str) + Send + Sync + 'static>;

struct LoggerState {
    sink: LogSink,
}

/// The C ABI's log callback.
///
/// # Safety contract
/// Nothing may unwind out of this function: a Rust panic crossing into C++ is undefined behavior.
/// `catch_unwind` converts a panicking sink into a dropped message, which is the same outcome the
/// collector's own swallow-all wrapper produces for a throwing C++ sink.
unsafe extern "C" fn log_trampoline(
    level: sys::hsm_log_level_t,
    message: *const c_char,
    user_data: *mut c_void,
) {
    let _ = catch_unwind(AssertUnwindSafe(|| {
        if user_data.is_null() {
            return;
        }
        // SAFETY: user_data is the `&LoggerState` we registered; the box lives in the Collector
        // and is dropped only after hsm_collector_destroy has returned.
        let state = &*(user_data as *const LoggerState);
        let text = if message.is_null() {
            String::new()
        } else {
            // SAFETY: the collector passes a NUL-terminated UTF-8 message valid for the call.
            CStr::from_ptr(message).to_string_lossy().into_owned()
        };
        (state.sink)(LogLevel::from_raw(level), &text);
    }));
}

type DirectiveHandler = Box<dyn Fn(&str, &str) + Send + Sync + 'static>;

struct DirectiveState {
    handler: DirectiveHandler,
}

/// The C ABI's directive callback. Nothing may unwind out of it.
unsafe extern "C" fn directive_trampoline(
    verb: *const c_char,
    payload: *const c_char,
    user_data: *mut c_void,
) {
    let _ = catch_unwind(AssertUnwindSafe(|| {
        if user_data.is_null() || verb.is_null() {
            return;
        }
        // SAFETY: user_data is the `&DirectiveState` we registered, alive until after destroy.
        let state = &*(user_data as *const DirectiveState);
        // SAFETY: the collector passes NUL-terminated strings valid for the call.
        let verb = CStr::from_ptr(verb).to_string_lossy();
        let payload = if payload.is_null() {
            std::borrow::Cow::Borrowed("")
        } else {
            CStr::from_ptr(payload).to_string_lossy()
        };
        (state.handler)(&verb, &payload);
    }));
}

/// The answer of [`Collector::server_get`].
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct ServerAnswer {
    /// The HTTP status.
    pub status: u16,
    pub body: Vec<u8>,
}

struct GetCall<'a> {
    should_cancel: &'a (dyn Fn() -> bool + Sync),
    answer: Option<ServerAnswer>,
}

unsafe extern "C" fn get_response_trampoline(
    status: i32,
    body: *const c_char,
    body_length: usize,
    user_data: *mut c_void,
) {
    let _ = catch_unwind(AssertUnwindSafe(|| {
        if user_data.is_null() {
            return;
        }
        // SAFETY: user_data is the `GetCall` of the server_get frame that is waiting for this
        // call on the same thread.
        let call = &mut *(user_data as *mut GetCall<'_>);
        let body = if body.is_null() || body_length == 0 {
            Vec::new()
        } else {
            // SAFETY: the collector passes `body_length` readable bytes, valid for the call.
            std::slice::from_raw_parts(body as *const u8, body_length).to_vec()
        };
        call.answer = Some(ServerAnswer {
            status: u16::try_from(status).unwrap_or(0),
            body,
        });
    }));
}

unsafe extern "C" fn get_cancel_trampoline(user_data: *mut c_void) -> bool {
    catch_unwind(AssertUnwindSafe(|| {
        if user_data.is_null() {
            return true;
        }
        // SAFETY: as in get_response_trampoline; only read here.
        let call = &*(user_data as *const GetCall<'_>);
        (call.should_cancel)()
    }))
    // A panicking check ends the transfer.
    .unwrap_or(true)
}

/// A native HSM collector instance.
///
/// Owns the underlying `hsm_collector_t` and disposes it on drop. Lifecycle and registration calls
/// are serialized internally: `hsm_collector.h` documents start/stop as "driven from one thread (or
/// serialized externally)", and this wrapper is that external serialization, which is what makes
/// `&self` methods sound to call from several threads.
pub struct Collector {
    handle: *mut sys::hsm_collector_t,
    /// Serializes lifecycle transitions and sensor registration.
    lifecycle: Mutex<()>,
    /// Every logger state ever installed. The C ABI keeps calling a sink until the collector is
    /// destroyed, and a replaced sink may still be running on a worker thread, so nothing is freed
    /// before `Drop`.
    ///
    /// The `Box` is load-bearing and not the redundant indirection clippy takes it for: the C side
    /// holds the address of each state, so the elements must never be relocated by a `Vec` regrow.
    #[allow(clippy::vec_box)]
    loggers: Mutex<Vec<Box<LoggerState>>>,
    /// The directive receivers, kept for the same reason and in the same way as `loggers`.
    #[allow(clippy::vec_box)]
    directive_handlers: Mutex<Vec<Box<DirectiveState>>>,
}

// SAFETY: every method takes `&self` and either (a) calls an entry point hsm_collector.h documents
// as callable from any thread (status, value posting) or (b) takes `lifecycle` first, providing the
// external serialization the header asks for. The handle is a stable pointer for the lifetime of
// the value.
unsafe impl Send for Collector {}
unsafe impl Sync for Collector {}

impl Collector {
    /// Create a collector. Nothing is sent until [`Collector::start`].
    pub fn new(options: &CollectorOptions) -> Result<Self> {
        let access_key = cstring("access_key", &options.access_key)?;
        let server_address = cstring("server_address", &options.server_address)?;
        let client_name = optional_cstring("client_name", options.client_name.as_deref())?;
        let module = optional_cstring("module", options.module.as_deref())?;
        let computer_name = optional_cstring("computer_name", options.computer_name.as_deref())?;

        let mut raw = sys::hsm_collector_options_t {
            access_key: access_key.as_ptr(),
            server_address: server_address.as_ptr(),
            port: i32::from(options.port),
            client_name: as_ptr(&client_name),
            module: as_ptr(&module),
            computer_name: as_ptr(&computer_name),
            allow_plaintext_transport: options.allow_plaintext_transport,
            ..sys::hsm_collector_options_t::default()
        };
        if let Some(period) = options.package_collect_period {
            raw.package_collect_period_ms = clamp_millis_i32(period);
        }
        if let Some(timeout) = options.request_timeout {
            raw.request_timeout_ms = clamp_millis_i32(timeout);
        }
        if let Some(size) = options.max_queue_size {
            raw.max_queue_size = i32::try_from(size).unwrap_or(i32::MAX);
        }
        if let Some(size) = options.max_values_in_package {
            raw.max_values_in_package = i32::try_from(size).unwrap_or(i32::MAX);
        }
        // Always explicit: unlike every other numeric field, the collector does NOT read 0 as
        // "take the default" here (hsm_collector.cpp: `dedup_window_ms_(options.exception_
        // deduplicator_window_ms)` with no `> 0 ?` fallback), and LogError treats a window of 0 as
        // "log every occurrence". Leaving it zeroed would turn a repeated failure -- an unreachable
        // server logs one error per dispatch -- into thousands of identical lines a day in the
        // journal, the probe's log file and `.module/Collector errors`.
        raw.exception_deduplicator_window_ms = clamp_millis(options.exception_deduplicator_window);

        let mut handle: *mut sys::hsm_collector_t = ptr::null_mut();
        // SAFETY: every pointer in `raw` is valid until the call returns, which is all the ABI
        // needs — the collector copies the strings it keeps.
        let code = unsafe { sys::hsm_collector_create(&raw, &mut handle) };
        // The collector copied the key into its own storage, so this wrapper's copy has no further
        // use: wipe it rather than leaving the key in freed heap for the life of the daemon. (Still
        // best-effort -- the collector's own C++ copy is not ours to clear.)
        wipe_cstring(access_key);
        if code != sys::HSM_RESULT_OK || handle.is_null() {
            // No handle yet, so there is no last_error to read. The message would risk echoing the
            // options back anyway, and those contain the access key.
            return Err(Error::from_code("collector create", code, String::new()));
        }

        Ok(Self {
            handle,
            lifecycle: Mutex::new(()),
            loggers: Mutex::new(Vec::new()),
            directive_handlers: Mutex::new(Vec::new()),
        })
    }

    /// Install a log sink. Both the collector's diagnostics and its deduplicated error messages
    /// arrive here, on collector-owned threads.
    ///
    /// A panicking sink is contained (the message is dropped); it never unwinds into C++.
    pub fn set_logger<F>(&self, sink: F) -> Result<()>
    where
        F: Fn(LogLevel, &str) + Send + Sync + 'static,
    {
        let state = Box::new(LoggerState {
            sink: Box::new(sink),
        });
        let user_data = (&*state as *const LoggerState) as *mut c_void;

        // Keep the state alive before it can be called.
        self.loggers
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner())
            .push(state);

        // SAFETY: `user_data` points at a box this collector owns until Drop.
        self.check("set logger", unsafe {
            sys::hsm_collector_set_logger(self.handle, Some(log_trampoline), user_data)
        })
    }

    /// Switch to the real libcurl HTTP transport. Must be called before [`Collector::start`].
    pub fn use_http_transport(&self) -> Result<()> {
        let _guard = self.lock();
        // SAFETY: valid handle; the ABI validates the lifecycle state itself.
        self.check("use http transport", unsafe {
            sys::hsm_collector_use_http_transport(self.handle)
        })
    }

    /// Switch to the collector session: one WebSocket to the server's session endpoint carries
    /// values and registrations, and nothing is sent over the HTTP routes. There is no fallback to
    /// them: while no session is up the values wait in the queue. Must be called before
    /// [`Collector::start`].
    pub fn use_session_transport(&self) -> Result<()> {
        let _guard = self.lock();
        // SAFETY: valid handle; the ABI validates the lifecycle state itself.
        self.check("use session transport", unsafe {
            sys::hsm_collector_use_session_transport(self.handle)
        })
    }

    /// Tell the server which folder `module` writes its log files to on `computer_name` (`None`: the
    /// collector's own computer name). The sensors stay under the collector's module. The last
    /// folder is the one sent, by every start and at once while running.
    pub fn report_log_folder_for(
        &self,
        computer_name: Option<&str>,
        module: &str,
        folder: &str,
    ) -> Result<()> {
        let computer_name = computer_name
            .map(|name| cstring("log folder computer name", name))
            .transpose()?;
        let module = cstring("log folder module", module)?;
        let folder = cstring("log folder", folder)?;
        let _guard = self.lock();
        // SAFETY: valid handle and NUL-terminated strings, all copied during the call.
        self.check("report the log folder", unsafe {
            sys::hsm_collector_report_log_folder_for(
                self.handle,
                computer_name
                    .as_ref()
                    .map_or(ptr::null(), |name| name.as_ptr()),
                module.as_ptr(),
                folder.as_ptr(),
            )
        })
    }

    /// Install the Linux `/proc` metric-source factory so the default host sensors report live
    /// values. Must be called before [`Collector::start`].
    ///
    /// Returns [`Error::Unsupported`] when this build was made without the `linux-default-sensors`
    /// feature — the symbol only exists in a collector that contains workstream 1 (#1414).
    pub fn install_linux_metric_sources(&self) -> Result<()> {
        #[cfg(feature = "linux-default-sensors")]
        {
            let _guard = self.lock();
            // SAFETY: valid handle; the ABI validates the lifecycle state and the platform.
            self.check("install linux metric sources", unsafe {
                sys::hsm_collector_install_linux_metric_sources(self.handle)
            })
        }
        #[cfg(not(feature = "linux-default-sensors"))]
        {
            Err(Error::Unsupported {
                feature: "linux-default-sensors",
            })
        }
    }

    /// Register the module self-sensors (`Service alive`, `Collector version`, `Collector errors`).
    /// These are driven by the collector itself and need no metric source.
    pub fn add_all_module_sensors(&self, product_version: Option<&str>) -> Result<()> {
        let version = optional_cstring("product_version", product_version)?;
        let _guard = self.lock();
        // SAFETY: valid handle; the string outlives the call.
        self.check("add module sensors", unsafe {
            sys::hsm_collector_add_all_module_sensors(self.handle, as_ptr(&version))
        })
    }

    /// Register `.module/Service alive`, `Collector version` and `Collector errors` — the module
    /// group without the process sensors and the product version, for a host that registers those
    /// individually (see [`Collector::add_default_sensor`]).
    pub fn add_collector_monitoring_sensors(&self) -> Result<()> {
        let _guard = self.lock();
        // SAFETY: valid handle.
        self.check("add collector monitoring sensors", unsafe {
            sys::hsm_collector_add_collector_monitoring_sensors(self.handle)
        })
    }

    /// Register one built-in sensor, so a host can pick its set instead of taking a whole group.
    ///
    /// `process_name` fills the `{proc}` segment of the process sensors' `Process <name>` node.
    /// Native hosts pass `None`, which keeps the collector's fixed `Process process` node: the same
    /// path on every host, so HSM alert templates written against it apply everywhere.
    pub fn add_default_sensor(&self, id: DefaultSensor, process_name: Option<&str>) -> Result<()> {
        let name = optional_cstring("process_name", process_name)?;
        // SAFETY: returns a plain value struct.
        let mut params = unsafe { sys::hsm_default_sensor_params_default() };
        params.process_name = as_ptr(&name);

        let _guard = self.lock();
        // SAFETY: valid handle; `params` and the name outlive the call; a NULL out_sensor means the
        // collector keeps the only reference (no handle to release).
        self.check("add default sensor", unsafe {
            sys::hsm_collector_add_default_sensor(
                self.handle,
                id.as_raw(),
                &params,
                ptr::null_mut(),
            )
        })
    }

    /// Register `.module/Version` and return its handle so the host can post its own version.
    ///
    /// The collector only emits that value itself from inside `add_all_module_sensors`, which a
    /// host registering its process sensors individually does not call.
    pub fn product_version_sensor(&self) -> Result<VersionSensor<'_>> {
        let mut handle = ptr::null_mut();
        let _guard = self.lock();
        // SAFETY: valid handle; NULL params take the defaults.
        let code = unsafe {
            sys::hsm_collector_add_default_sensor(
                self.handle,
                sys::HSM_DEFAULT_PRODUCT_VERSION,
                ptr::null(),
                &mut handle,
            )
        };
        self.check("add product version sensor", code)?;
        // SAFETY: the ABI returned OK, so the handle is live.
        Ok(VersionSensor(unsafe { RawSensor::from_raw(self, handle) }))
    }

    /// Register one of the catalog's TCP counter sensors under `.computer/Network/` and return its
    /// handle, so a host with its own source can feed it.
    ///
    /// The registration is the catalog row, so it is the one Windows hosts send byte for byte
    /// (Int, KeepHistory 90 days, the catalog TTL and description). The collector reads these
    /// counters itself only on Windows; on Linux no metric source binds them, and they post only
    /// what the host adds.
    pub fn network_counter_sensor(&self, counter: NetworkCounter) -> Result<IntSensor<'_>> {
        let mut handle = ptr::null_mut();
        let _guard = self.lock();
        // SAFETY: valid handle; NULL params take the defaults (the network rows read none).
        let code = unsafe {
            sys::hsm_collector_add_default_sensor(
                self.handle,
                counter.as_raw(),
                ptr::null(),
                &mut handle,
            )
        };
        self.check("add network counter sensor", code)?;
        // SAFETY: the ABI returned OK, so the handle is a live Int sensor of this collector.
        Ok(IntSensor(unsafe { RawSensor::from_raw(self, handle) }))
    }

    /// The value payloads the in-memory sender recorded (tests only: with no transport installed
    /// nothing leaves the process, and the collector keeps what it would have sent).
    #[doc(hidden)]
    pub fn sent_payloads(&self) -> Vec<String> {
        let _guard = self.lock();
        // SAFETY: valid handle; every returned pointer is collector-owned text copied out under
        // the lock.
        unsafe {
            let count = sys::hsm_collector_sent_count(self.handle);
            (0..count)
                .filter_map(|index| {
                    let mut json = ptr::null();
                    if sys::hsm_collector_get_sent_json(self.handle, index, &mut json)
                        != sys::HSM_RESULT_OK
                        || json.is_null()
                    {
                        return None;
                    }
                    Some(CStr::from_ptr(json).to_string_lossy().into_owned())
                })
                .collect()
        }
    }

    /// The canonical registration JSON of every sensor registered so far, in registration order.
    /// This is exactly what the collector sends to `/commands` at Start.
    pub fn registrations(&self) -> Vec<String> {
        let _guard = self.lock();
        // SAFETY: valid handle; every returned pointer is collector-owned text copied out while
        // the lock prevents a concurrent registration from invalidating it.
        unsafe {
            let count = sys::hsm_collector_registration_count(self.handle);
            (0..count)
                .filter_map(|index| {
                    let mut json = ptr::null();
                    let code =
                        sys::hsm_collector_get_registration_json(self.handle, index, &mut json);
                    (code == sys::HSM_RESULT_OK && !json.is_null())
                        .then(|| CStr::from_ptr(json).to_string_lossy().into_owned())
                })
                .collect()
        }
    }

    /// Register the host default-sensor catalog. Values only flow once a metric-source factory is
    /// installed for this platform.
    pub fn add_all_computer_sensors(&self) -> Result<()> {
        let _guard = self.lock();
        // SAFETY: valid handle.
        self.check("add computer sensors", unsafe {
            sys::hsm_collector_add_all_computer_sensors(self.handle)
        })
    }

    /// Register the queue self-diagnostics (overflow, package size, process time).
    pub fn add_all_queue_diagnostic_sensors(&self) -> Result<()> {
        let _guard = self.lock();
        // SAFETY: valid handle.
        self.check("add queue diagnostic sensors", unsafe {
            sys::hsm_collector_add_all_queue_diagnostic_sensors(self.handle)
        })
    }

    pub fn double_sensor(&self, path: &str, options: &SensorOptions) -> Result<DoubleSensor<'_>> {
        Ok(DoubleSensor(self.instant_sensor(
            path,
            sys::HSM_SENSOR_TYPE_DOUBLE,
            options,
        )?))
    }

    pub fn int_sensor(&self, path: &str, options: &SensorOptions) -> Result<IntSensor<'_>> {
        Ok(IntSensor(self.instant_sensor(
            path,
            sys::HSM_SENSOR_TYPE_INT,
            options,
        )?))
    }

    pub fn bool_sensor(&self, path: &str, options: &SensorOptions) -> Result<BoolSensor<'_>> {
        Ok(BoolSensor(self.instant_sensor(
            path,
            sys::HSM_SENSOR_TYPE_BOOLEAN,
            options,
        )?))
    }

    pub fn string_sensor(&self, path: &str, options: &SensorOptions) -> Result<StringSensor<'_>> {
        Ok(StringSensor(self.instant_sensor(
            path,
            sys::HSM_SENSOR_TYPE_STRING,
            options,
        )?))
    }

    /// Enum sensor with its option set registered once, at creation.
    pub fn enum_sensor(
        &self,
        path: &str,
        description: Option<&str>,
        options: &[EnumOption],
    ) -> Result<EnumSensor<'_>> {
        let path = cstring("sensor path", path)?;
        let description = optional_cstring("sensor description", description)?;
        let enum_options = RawEnumOptions::new(options)?;

        let mut handle = ptr::null_mut();
        let _guard = self.lock();
        // SAFETY: path/description/options all outlive the call; the collector copies what it keeps.
        let code = unsafe {
            sys::hsm_collector_create_enum_sensor_with_options(
                self.handle,
                path.as_ptr(),
                as_ptr(&description),
                enum_options.as_ptr(),
                enum_options.len(),
                &mut handle,
            )
        };
        self.check("create enum sensor", code)?;
        // SAFETY: the ABI returned OK, so the handle is a live sensor of this collector.
        Ok(EnumSensor(unsafe { RawSensor::from_raw(self, handle) }))
    }

    /// Enum sensor with its option set AND the sensor options (TTL, `aggregate_data`, computer
    /// anchoring, …) — the managed `CreateEnumSensor(path, new EnumSensorOptions { … })`, e.g. the
    /// `Service status` shape: enum options + `aggregate_data = true` + an attached alert.
    ///
    /// Unlike the managed `EnumSensorOptions`, nothing defaults to `AggregateData = true` here:
    /// `None` emits null, so a state sensor sets it explicitly.
    pub fn enum_sensor_with_options(
        &self,
        path: &str,
        options: &SensorOptions,
        enum_options: &[EnumOption],
    ) -> Result<EnumSensor<'_>> {
        let path = cstring("sensor path", path)?;
        let description = optional_cstring("sensor description", options.description.as_deref())?;
        let enum_options = RawEnumOptions::new(enum_options)?;

        // SAFETY: returns a plain value struct.
        let mut raw = unsafe { sys::hsm_sensor_options_default() };
        options.apply(&mut raw);
        raw.description = as_ptr(&description);

        let mut handle = ptr::null_mut();
        let _guard = self.lock();
        // SAFETY: path, the options struct and everything it points at outlive the call; the
        // collector copies what it keeps.
        let code = unsafe {
            sys::hsm_collector_create_enum_sensor_with_sensor_options(
                self.handle,
                path.as_ptr(),
                &raw,
                enum_options.as_ptr(),
                enum_options.len(),
                &mut handle,
            )
        };
        self.check("create enum sensor", code)?;
        // SAFETY: the ABI returned OK, so the handle is a live sensor of this collector.
        Ok(EnumSensor(unsafe { RawSensor::from_raw(self, handle) }))
    }

    /// `DoubleBar` sensor aggregating into `bar_period` windows.
    pub fn double_bar_sensor(
        &self,
        path: &str,
        bar_period: Duration,
        post_period: Duration,
        precision: i32,
        options: &SensorOptions,
    ) -> Result<DoubleBarSensor<'_>> {
        let path = cstring("sensor path", path)?;
        let description = optional_cstring("sensor description", options.description.as_deref())?;

        // SAFETY: returns a plain value struct; no pointers are dereferenced.
        let mut raw = unsafe { sys::hsm_sensor_options_default() };
        options.apply(&mut raw);
        raw.description = as_ptr(&description);

        let mut handle = ptr::null_mut();
        let _guard = self.lock();
        // SAFETY: path/description outlive the call.
        let code = unsafe {
            sys::hsm_collector_create_double_bar_sensor_with_options(
                self.handle,
                path.as_ptr(),
                clamp_millis(bar_period),
                clamp_millis(post_period),
                precision,
                &raw,
                &mut handle,
            )
        };
        self.check("create double bar sensor", code)?;
        // SAFETY: the ABI returned OK, so the handle is live.
        Ok(DoubleBarSensor(unsafe {
            RawSensor::from_raw(self, handle)
        }))
    }

    fn instant_sensor(
        &self,
        path: &str,
        sensor_type: sys::hsm_sensor_type_t,
        options: &SensorOptions,
    ) -> Result<RawSensor<'_>> {
        let path = cstring("sensor path", path)?;
        let description = optional_cstring("sensor description", options.description.as_deref())?;

        // SAFETY: returns a plain value struct.
        let mut raw = unsafe { sys::hsm_sensor_options_default() };
        options.apply(&mut raw);
        raw.description = as_ptr(&description);

        let mut handle = ptr::null_mut();
        let _guard = self.lock();
        // SAFETY: path/description outlive the call.
        let code = unsafe {
            sys::hsm_collector_create_sensor_with_options(
                self.handle,
                path.as_ptr(),
                sensor_type,
                &raw,
                &mut handle,
            )
        };
        self.check("create sensor", code)?;
        // SAFETY: the ABI returned OK, so the handle is live.
        Ok(unsafe { RawSensor::from_raw(self, handle) })
    }

    /// Start the collector: register every sensor and begin dispatching.
    pub fn start(&self) -> Result<()> {
        let _guard = self.lock();
        // SAFETY: valid handle; serialized by `lifecycle`.
        self.check("collector start", unsafe {
            sys::hsm_collector_start(self.handle)
        })
    }

    /// Stop the collector. The drain is bounded internally, so this cannot block a host restart.
    pub fn stop(&self) -> Result<()> {
        let _guard = self.lock();
        // SAFETY: valid handle; serialized by `lifecycle`.
        self.check("collector stop", unsafe {
            sys::hsm_collector_stop(self.handle)
        })
    }

    /// Terminal, idempotent shutdown. Called automatically on drop.
    pub fn dispose(&self) {
        let _guard = self.lock();
        // SAFETY: valid handle; dispose never fails and is callable from any state.
        unsafe { sys::hsm_collector_dispose(self.handle) };
    }

    pub fn status(&self) -> CollectorStatus {
        // SAFETY: hsm_collector.h documents status as safe from any thread and any state.
        CollectorStatus::from_raw(unsafe { sys::hsm_collector_status(self.handle) })
    }

    /// Add a header to every request this collector makes to the server (`X-Agent-Version` makes
    /// the server send directives). Must be called before [`Collector::start`].
    pub fn set_extra_request_header(&self, name: &str, value: &str) -> Result<()> {
        let name = cstring("header name", name)?;
        let value = cstring("header value", value)?;
        let _guard = self.lock();
        // SAFETY: valid handle; the collector copies both strings.
        self.check("set extra request header", unsafe {
            sys::hsm_collector_set_extra_request_header(self.handle, name.as_ptr(), value.as_ptr())
        })
    }

    /// Install the receiver of the server's directives (`verb`, `payload`): called on the
    /// collector's send or session thread, so it must return at once. A panicking receiver is
    /// contained. Must be called before [`Collector::start`].
    pub fn set_directive_handler<F>(&self, handler: F) -> Result<()>
    where
        F: Fn(&str, &str) + Send + Sync + 'static,
    {
        let state = Box::new(DirectiveState {
            handler: Box::new(handler),
        });
        let user_data = (&*state as *const DirectiveState) as *mut c_void;
        // Kept until Drop: the collector may call it until it is destroyed.
        self.directive_handlers
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner())
            .push(state);
        let _guard = self.lock();
        // SAFETY: `user_data` points at a box this collector owns until Drop.
        self.check("set directive handler", unsafe {
            sys::hsm_collector_set_server_directive_handler(
                self.handle,
                Some(directive_trampoline),
                user_data,
            )
        })
    }

    /// One GET of `path` (`/api/...`, with its query) on this collector's server, with the same
    /// address, TLS settings, request timeout, access key and headers as its data path (#2040).
    /// Blocks the calling thread for up to the request timeout, so never call it from a collector
    /// callback; `should_cancel` is polled about once a second and ends the transfer when it
    /// answers true. Any HTTP status is an answer; a body over `max_body_bytes` is an error
    /// ([`Error::code`] `HSM_RESULT_LIMIT_EXCEEDED`), and so is a failed transfer.
    pub fn server_get(
        &self,
        path: &str,
        max_body_bytes: usize,
        should_cancel: &(dyn Fn() -> bool + Sync),
    ) -> Result<ServerAnswer> {
        let path = cstring("path", path)?;
        let mut call = GetCall {
            should_cancel,
            answer: None,
        };
        // SAFETY: valid handle; `call` outlives the call, and the ABI calls both callbacks only
        // on this thread, before it returns.
        let code = unsafe {
            sys::hsm_collector_server_get(
                self.handle,
                path.as_ptr(),
                max_body_bytes,
                Some(get_response_trampoline),
                Some(get_cancel_trampoline),
                (&mut call as *mut GetCall<'_>) as *mut c_void,
            )
        };
        self.check("server get", code)?;
        call.answer.ok_or_else(|| {
            Error::from_code(
                "server get",
                sys::HSM_RESULT_INTERNAL_ERROR,
                "no answer was handed over".into(),
            )
        })
    }

    /// Whether the sender reports the server reachable. Callable in any lifecycle state.
    pub fn test_connection(&self) -> Result<()> {
        // SAFETY: valid handle; documented as callable in any state.
        self.check("test connection", unsafe {
            sys::hsm_collector_test_connection(self.handle)
        })
    }

    /// The collector's last recorded error text.
    pub fn last_error(&self) -> String {
        // SAFETY: valid handle; the ABI never returns NULL here. Since collector 0.8.2 (#1444)
        // the text lives in the CALLING THREAD's buffer and stays valid until this thread calls
        // hsm_collector_last_error again — another thread's error cannot overwrite it — so the
        // copy below is enough.
        unsafe {
            let text = sys::hsm_collector_last_error(self.handle);
            if text.is_null() {
                String::new()
            } else {
                CStr::from_ptr(text).to_string_lossy().into_owned()
            }
        }
    }

    /// Start building an alert. Attach the result with `attach_alert` on a sensor handle (before
    /// [`Collector::start`], or right after creating a sensor while it runs); the alert is owned by
    /// this collector and freed with it.
    pub fn alert(&self, kind: AlertKind) -> Result<AlertBuilder<'_>> {
        let mut handle = ptr::null_mut();
        // SAFETY: valid handle; the collector keeps the alert until it is destroyed.
        let code =
            unsafe { sys::hsm_collector_create_alert(self.handle, kind.as_raw(), &mut handle) };
        self.check("create alert", code)?;
        // SAFETY: the ABI returned OK, so the alert is live for this collector's lifetime.
        Ok(unsafe { AlertBuilder::from_raw(handle, self) })
    }

    /// Run `action` under the lock that serializes registration and lifecycle transitions.
    pub(crate) fn with_registration_lock<T>(&self, action: impl FnOnce() -> T) -> T {
        let _guard = self.lock();
        action()
    }

    fn lock(&self) -> std::sync::MutexGuard<'_, ()> {
        // A poisoned lifecycle lock means some other thread panicked mid-transition. The collector
        // itself is unaffected (its state lives in C++), so recovering is strictly better than
        // turning one panic into a cascade of them in a long-running daemon.
        self.lifecycle
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner())
    }

    fn check(&self, operation: &'static str, code: sys::hsm_result_t) -> Result<()> {
        if code == sys::HSM_RESULT_OK {
            Ok(())
        } else {
            Err(Error::from_code(operation, code, self.last_error()))
        }
    }
}

impl Drop for Collector {
    fn drop(&mut self) {
        // SAFETY: dispose is the graceful terminal transition (it stops a running collector and
        // joins its threads, so no callback can be in flight afterwards); destroy then frees the
        // handle. Both are called exactly once. The logger boxes are dropped after this function
        // returns, i.e. strictly after the last possible callback.
        unsafe {
            sys::hsm_collector_dispose(self.handle);
            sys::hsm_collector_destroy(self.handle);
        }
    }
}

/// Overwrite a C string's bytes before it is freed. Used for the access key, which this wrapper
/// copies out of [`CollectorOptions`] to hand to the ABI.
fn wipe_cstring(value: CString) {
    let mut bytes = value.into_bytes_with_nul();
    for byte in bytes.iter_mut() {
        // SAFETY-adjacent: write_volatile keeps the compiler from eliding a write to a buffer that
        // is about to be dropped.
        unsafe { std::ptr::write_volatile(byte, 0) };
    }
}

/// An enum option set marshalled for the ABI: the C strings and the array of pointers into them,
/// kept together so the pointers cannot outlive their storage.
struct RawEnumOptions {
    raw: Vec<sys::hsm_enum_option_t>,
    // Only held so the pointers in `raw` stay valid; never read directly.
    _values: Vec<CString>,
    _descriptions: Vec<Option<CString>>,
}

impl RawEnumOptions {
    fn new(options: &[EnumOption]) -> Result<Self> {
        let mut values = Vec::with_capacity(options.len());
        let mut descriptions = Vec::with_capacity(options.len());
        for option in options {
            values.push(cstring("enum option value", &option.value)?);
            descriptions.push(optional_cstring(
                "enum option description",
                option.description.as_deref(),
            )?);
        }
        // A CString's heap buffer does not move when the Vec holding it moves, so these pointers
        // stay valid for as long as `values`/`descriptions` live inside this struct.
        let raw = options
            .iter()
            .enumerate()
            .map(|(index, option)| sys::hsm_enum_option_t {
                key: option.key,
                value: values[index].as_ptr(),
                color: option.color,
                description: as_ptr(&descriptions[index]),
            })
            .collect();
        Ok(Self {
            raw,
            _values: values,
            _descriptions: descriptions,
        })
    }

    fn as_ptr(&self) -> *const sys::hsm_enum_option_t {
        self.raw.as_ptr()
    }

    fn len(&self) -> usize {
        self.raw.len()
    }
}

fn cstring(field: &'static str, value: &str) -> Result<CString> {
    CString::new(value).map_err(|err| Error::nul(field, err))
}

fn optional_cstring(field: &'static str, value: Option<&str>) -> Result<Option<CString>> {
    value.map(|text| cstring(field, text)).transpose()
}

fn as_ptr(value: &Option<CString>) -> *const c_char {
    value.as_ref().map_or(ptr::null(), |text| text.as_ptr())
}
