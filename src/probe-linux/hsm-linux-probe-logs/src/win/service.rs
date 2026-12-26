//! `HsmVector` through the agent's service control code (#2040, part W2): the Windows
//! [`VectorService`].
//!
//! The agent's C++ owns the SCM (it registers, updates and removes the service, step 4), so this
//! layer asks it through C callbacks ([`HostCallbacks`], `hsm_logs_host_t` in
//! `include/hsm_agent_logs.h`): query the state, start, stop, set the start type, restart. What
//! the portable `Applier` asks of the service maps onto them:
//!
//! * start (`enable_and_start`): automatic start, then start. A service an administrator set to
//!   Disabled is never touched: nothing starts, and the pass says why;
//! * stop (`disable_and_stop`): stop, then manual start — again never over Disabled;
//! * restart: the host's restart (stop, wait, start);
//! * reload: Vector on Windows has no `SIGHUP`. The agent rewrites the base file instead (the same
//!   bytes, a new file): `--watch-config` sees it and reloads, and a reload resolves the secrets
//!   again, so rotated logins are read. The `Applier` confirms it from `vector_reloaded_total` and
//!   restarts when it is not confirmed.
//!
//! The callbacks are called only from inside `hsm_logs_pass`, on its thread, and must not throw.

use std::ffi::{c_char, c_void, CStr};
use std::path::PathBuf;

use crate::service::VectorService;

/// `hsm_logs_start_type_t`: the agent's `StartType`.
pub const START_AUTOMATIC: i32 = 0;
pub const START_MANUAL: i32 = 1;
pub const START_DISABLED: i32 = 2;

/// `hsm_logs_service_state_t`.
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct ServiceState {
    /// Non-zero when `HsmVector` is registered.
    pub exists: i32,
    /// Non-zero when it is anything but stopped (a pending state included).
    pub running: i32,
    /// [`START_AUTOMATIC`], [`START_MANUAL`] or [`START_DISABLED`].
    pub start_type: i32,
}

/// The size of the error buffer every callback may write a NUL-terminated message into.
pub const ERROR_SIZE: usize = 512;

pub type QueryFn = unsafe extern "C" fn(
    context: *mut c_void,
    state: *mut ServiceState,
    error: *mut c_char,
    error_size: usize,
) -> i32;
pub type ActionFn =
    unsafe extern "C" fn(context: *mut c_void, error: *mut c_char, error_size: usize) -> i32;
pub type SetStartFn = unsafe extern "C" fn(
    context: *mut c_void,
    start_type: i32,
    error: *mut c_char,
    error_size: usize,
) -> i32;

/// `hsm_logs_host_t`: what the agent gives the layer. Every callback returns 0 on success; on a
/// failure it returns anything else and may write why into `error` (NUL-terminated, at most
/// `error_size` bytes).
#[repr(C)]
#[derive(Clone, Copy)]
pub struct HostCallbacks {
    pub context: *mut c_void,
    pub query_state: Option<QueryFn>,
    pub start: Option<ActionFn>,
    pub stop: Option<ActionFn>,
    pub set_start_type: Option<SetStartFn>,
    pub restart: Option<ActionFn>,
}

/// The service through the callbacks.
pub struct ScmService {
    host: HostCallbacks,
    /// The base file in Vector's watched folder, rewritten to make Vector reload.
    pub reload_file: PathBuf,
}

/// Run one callback with an error buffer; `Err` names `what` and the host's reason.
fn call(what: &str, run: impl FnOnce(*mut c_char, usize) -> i32) -> Result<(), String> {
    let mut buffer = [0u8; ERROR_SIZE];
    let code = run(buffer.as_mut_ptr().cast(), buffer.len());
    if code == 0 {
        return Ok(());
    }
    buffer[ERROR_SIZE - 1] = 0;
    let reason = CStr::from_bytes_until_nul(&buffer)
        .map(|text| text.to_string_lossy().into_owned())
        .unwrap_or_default();
    Err(if reason.is_empty() {
        format!("{what} HsmVector failed ({code})")
    } else {
        format!("{what} HsmVector: {reason}")
    })
}

impl ScmService {
    /// Every callback must be there.
    pub fn new(host: HostCallbacks, reload_file: PathBuf) -> Result<Self, String> {
        if host.query_state.is_none()
            || host.start.is_none()
            || host.stop.is_none()
            || host.set_start_type.is_none()
            || host.restart.is_none()
        {
            return Err("hsm_logs_host_t: every callback must be set".into());
        }
        Ok(Self { host, reload_file })
    }

    pub fn state(&mut self) -> Result<ServiceState, String> {
        let mut state = ServiceState::default();
        let query = self.host.query_state.ok_or("no query_state")?;
        let context = self.host.context;
        // SAFETY: the host's callback, with its own context and buffers that live across the call.
        call("query", |error, size| unsafe {
            query(context, &mut state, error, size)
        })?;
        if state.exists == 0 {
            return Err("HsmVector is not installed".into());
        }
        Ok(state)
    }

    fn action(&mut self, what: &str, action: Option<ActionFn>) -> Result<(), String> {
        let action = action.ok_or_else(|| format!("no {what} callback"))?;
        let context = self.host.context;
        // SAFETY: as in `state`.
        call(what, |error, size| unsafe { action(context, error, size) })
    }

    fn set_start_type(&mut self, start_type: i32) -> Result<(), String> {
        let set = self
            .host
            .set_start_type
            .ok_or("no set_start_type callback")?;
        let context = self.host.context;
        // SAFETY: as in `state`.
        call("set the start type of", |error, size| unsafe {
            set(context, start_type, error, size)
        })
    }
}

impl VectorService for ScmService {
    fn is_active(&mut self) -> Result<bool, String> {
        Ok(self.state()?.running != 0)
    }

    fn enable_and_start(&mut self) -> Result<(), String> {
        let state = self.state()?;
        if state.start_type == START_DISABLED {
            return Err(
                "HsmVector is disabled (an administrator's choice, left as it is): not started"
                    .into(),
            );
        }
        if state.start_type != START_AUTOMATIC {
            self.set_start_type(START_AUTOMATIC)?;
        }
        if state.running == 0 {
            self.action("start", self.host.start)?;
        }
        Ok(())
    }

    fn disable_and_stop(&mut self) -> Result<(), String> {
        let state = self.state()?;
        if state.running != 0 {
            self.action("stop", self.host.stop)?;
        }
        if state.start_type == START_AUTOMATIC {
            self.set_start_type(START_MANUAL)?;
        }
        Ok(())
    }

    fn restart(&mut self) -> Result<(), String> {
        if self.state()?.start_type == START_DISABLED {
            return Err(
                "HsmVector is disabled (an administrator's choice, left as it is): not restarted"
                    .into(),
            );
        }
        self.action("restart", self.host.restart)
    }

    fn reload(&mut self) -> Result<(), String> {
        let bytes = std::fs::read(&self.reload_file)
            .map_err(|error| format!("cannot read {}: {error}", self.reload_file.display()))?;
        crate::win::writes::write_atomic(&self.reload_file, &bytes)
            .map_err(|error| format!("cannot rewrite {}: {error}", self.reload_file.display()))
    }
}

#[cfg(test)]
pub(crate) mod tests {
    use super::*;
    use std::cell::RefCell;

    /// A fake SCM behind the callbacks: its state and the calls made.
    #[derive(Default)]
    pub(crate) struct FakeScm {
        pub state: ServiceState,
        pub calls: Vec<String>,
        pub fail: Option<&'static str>,
    }

    fn fake(context: *mut c_void) -> &'static RefCell<FakeScm> {
        // SAFETY: the tests pass a pointer to a RefCell<FakeScm> that outlives the service.
        unsafe { &*(context as *const RefCell<FakeScm>) }
    }

    fn fail(scm: &FakeScm, what: &str, error: *mut c_char, size: usize) -> i32 {
        if scm.fail != Some(what) {
            return 0;
        }
        let message = b"access denied\0";
        // SAFETY: the buffer has `size` bytes; the message is shorter.
        unsafe {
            std::ptr::copy_nonoverlapping(message.as_ptr(), error.cast(), message.len().min(size))
        };
        5
    }

    unsafe extern "C" fn query(
        context: *mut c_void,
        state: *mut ServiceState,
        error: *mut c_char,
        size: usize,
    ) -> i32 {
        let scm = fake(context).borrow();
        *state = scm.state;
        fail(&scm, "query", error, size)
    }

    unsafe extern "C" fn start(context: *mut c_void, error: *mut c_char, size: usize) -> i32 {
        let mut scm = fake(context).borrow_mut();
        scm.calls.push("start".into());
        scm.state.running = 1;
        fail(&scm, "start", error, size)
    }

    unsafe extern "C" fn stop(context: *mut c_void, error: *mut c_char, size: usize) -> i32 {
        let mut scm = fake(context).borrow_mut();
        scm.calls.push("stop".into());
        scm.state.running = 0;
        fail(&scm, "stop", error, size)
    }

    unsafe extern "C" fn restart(context: *mut c_void, error: *mut c_char, size: usize) -> i32 {
        let mut scm = fake(context).borrow_mut();
        scm.calls.push("restart".into());
        scm.state.running = 1;
        fail(&scm, "restart", error, size)
    }

    unsafe extern "C" fn set_start(
        context: *mut c_void,
        start_type: i32,
        error: *mut c_char,
        size: usize,
    ) -> i32 {
        let mut scm = fake(context).borrow_mut();
        scm.calls.push(format!("start type {start_type}"));
        scm.state.start_type = start_type;
        fail(&scm, "set", error, size)
    }

    pub(crate) fn callbacks(scm: &RefCell<FakeScm>) -> HostCallbacks {
        HostCallbacks {
            context: scm as *const RefCell<FakeScm> as *mut c_void,
            query_state: Some(query),
            start: Some(start),
            stop: Some(stop),
            set_start_type: Some(set_start),
            restart: Some(restart),
        }
    }

    #[test]
    fn start_and_stop_switch_the_start_type_but_never_over_disabled() {
        let scm = RefCell::new(FakeScm {
            state: ServiceState {
                exists: 1,
                running: 0,
                start_type: START_MANUAL,
            },
            ..FakeScm::default()
        });
        let mut service = ScmService::new(callbacks(&scm), PathBuf::from("unused")).unwrap();
        assert!(!service.is_active().unwrap());
        service.enable_and_start().unwrap();
        assert!(service.is_active().unwrap());
        service.disable_and_stop().unwrap();
        assert_eq!(
            scm.borrow().calls,
            vec!["start type 0", "start", "stop", "start type 1"]
        );
        // An administrator's Disabled: nothing is started, and the start type stays.
        scm.borrow_mut().state.start_type = START_DISABLED;
        scm.borrow_mut().calls.clear();
        assert!(service.enable_and_start().unwrap_err().contains("disabled"));
        assert!(service.restart().is_err());
        service.disable_and_stop().unwrap();
        assert!(scm.borrow().calls.is_empty(), "{:?}", scm.borrow().calls);
        // The host's reason reaches the message.
        scm.borrow_mut().state.start_type = START_MANUAL;
        scm.borrow_mut().fail = Some("start");
        assert_eq!(
            service.enable_and_start().unwrap_err(),
            "start HsmVector: access denied"
        );
        scm.borrow_mut().state.exists = 0;
        scm.borrow_mut().fail = None;
        assert!(service.is_active().unwrap_err().contains("not installed"));
        let mut missing = callbacks(&scm);
        missing.restart = None;
        assert!(ScmService::new(missing, PathBuf::new()).is_err());
    }
}
