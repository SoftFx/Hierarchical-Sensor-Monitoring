//! `vector validate` on Windows (#2040, part W2), the Windows [`Validator`].
//!
//! The agent runs as LocalSystem, and `vector validate --resolve-secrets` reads files the server's
//! configuration names. So the child runs with as little as Windows gives:
//!
//! * a restricted copy of the agent's token (`CreateRestrictedToken(DISABLE_MAX_PRIVILEGE)`: every
//!   privilege but `SeChangeNotifyPrivilege` removed) at low integrity (it may write nothing that
//!   has the default medium label, which is every file);
//! * inside a job object of its own: killed with the job when the handle closes, 512 MiB for the
//!   whole job, no breakaway; a validate that does not finish within the timeout (60 s) is killed
//!   with everything it started;
//! * an empty environment (nothing in the agent's, `VECTOR_*` above all, changes what it checks),
//!   only its own standard handles inherited (`PROC_THREAD_ATTRIBUTE_HANDLE_LIST`), no window.
//!
//! What it printed is passed on only through [`crate::apply::summary`]: its error lines, with
//! quoted text removed.

use std::ffi::{OsStr, OsString};
use std::fs::File;
use std::io::Read;
use std::mem::size_of;
use std::os::windows::ffi::OsStrExt;
use std::os::windows::io::{AsRawHandle, FromRawHandle, OwnedHandle, RawHandle};
use std::path::{Path, PathBuf};
use std::thread;
use std::time::Duration;

use windows_sys::Win32::Foundation::{
    SetHandleInformation, HANDLE, HANDLE_FLAG_INHERIT, WAIT_OBJECT_0, WAIT_TIMEOUT,
};
use windows_sys::Win32::Security::{
    CreateRestrictedToken, CreateWellKnownSid, SetTokenInformation, TokenIntegrityLevel,
    WinLowLabelSid, DISABLE_MAX_PRIVILEGE, SECURITY_ATTRIBUTES, SECURITY_MAX_SID_SIZE,
    SID_AND_ATTRIBUTES, TOKEN_ADJUST_DEFAULT, TOKEN_ASSIGN_PRIMARY, TOKEN_DUPLICATE,
    TOKEN_MANDATORY_LABEL, TOKEN_QUERY,
};
use windows_sys::Win32::System::JobObjects::{
    AssignProcessToJobObject, CreateJobObjectW, JobObjectExtendedLimitInformation,
    SetInformationJobObject, TerminateJobObject, JOBOBJECT_EXTENDED_LIMIT_INFORMATION,
    JOB_OBJECT_LIMIT_DIE_ON_UNHANDLED_EXCEPTION, JOB_OBJECT_LIMIT_JOB_MEMORY,
    JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE,
};
use windows_sys::Win32::System::Pipes::CreatePipe;
use windows_sys::Win32::System::SystemServices::SE_GROUP_INTEGRITY;
use windows_sys::Win32::System::Threading::{
    CreateProcessAsUserW, DeleteProcThreadAttributeList, GetCurrentProcess, GetExitCodeProcess,
    InitializeProcThreadAttributeList, OpenProcessToken, ResumeThread, TerminateProcess,
    UpdateProcThreadAttribute, WaitForSingleObject, CREATE_NO_WINDOW, CREATE_SUSPENDED,
    CREATE_UNICODE_ENVIRONMENT, EXTENDED_STARTUPINFO_PRESENT, LPPROC_THREAD_ATTRIBUTE_LIST,
    PROCESS_INFORMATION, PROC_THREAD_ATTRIBUTE_HANDLE_LIST, STARTF_USESTDHANDLES, STARTUPINFOEXW,
};

use crate::apply::{summary, Validator};
use crate::win::handles::wide;

/// The bundled Vector's `validate`, run as described in the module.
pub struct WinValidate {
    pub binary: PathBuf,
    pub timeout: Duration,
    /// The job's memory limit.
    pub memory_limit: usize,
}

impl WinValidate {
    pub const DEFAULT_TIMEOUT: Duration = Duration::from_secs(60);
    pub const DEFAULT_MEMORY_LIMIT: usize = 512 << 20;

    pub fn new(binary: PathBuf) -> Self {
        Self {
            binary,
            timeout: Self::DEFAULT_TIMEOUT,
            memory_limit: Self::DEFAULT_MEMORY_LIMIT,
        }
    }
}

impl Validator for WinValidate {
    fn validate(&mut self, files: &[PathBuf], dirs: &[PathBuf]) -> Result<(), String> {
        let mut args: Vec<OsString> = ["validate", "--no-environment", "--resolve-secrets"]
            .iter()
            .map(OsString::from)
            .collect();
        for file in files {
            args.push("--config-json".into());
            args.push(file.as_os_str().to_owned());
        }
        for dir in dirs {
            args.push("--config-dir".into());
            args.push(dir.as_os_str().to_owned());
        }
        let output = run_restricted(&self.binary, &args, self.timeout, self.memory_limit)?;
        let mut text = String::from_utf8_lossy(&output.stdout).into_owned();
        text.push('\n');
        text.push_str(&String::from_utf8_lossy(&output.stderr));
        match output.status {
            None => Err(format!(
                "vector validate did not finish within {} s and was killed",
                self.timeout.as_secs()
            )),
            Some(0) => Ok(()),
            Some(code) => Err(summary(&text, i32::try_from(code).ok())),
        }
    }
}

/// What a restricted child came to.
#[derive(Debug)]
pub struct Output {
    /// The exit code; `None` when it was killed at the timeout.
    pub status: Option<u32>,
    pub stdout: Vec<u8>,
    pub stderr: Vec<u8>,
}

fn last_error(what: &str) -> String {
    format!("{what}: {}", std::io::Error::last_os_error())
}

fn owned(handle: HANDLE) -> OwnedHandle {
    // SAFETY: a handle this module just received and owns.
    unsafe { OwnedHandle::from_raw_handle(handle as RawHandle) }
}

/// One argument quoted as the C runtime parses a command line.
fn quote(arg: &OsStr, out: &mut Vec<u16>) {
    let units: Vec<u16> = arg.encode_wide().collect();
    let plain = !units.is_empty()
        && !units.iter().any(|&unit| {
            unit == u16::from(b' ') || unit == u16::from(b'\t') || unit == u16::from(b'"')
        });
    if plain {
        out.extend(units);
        return;
    }
    out.push(u16::from(b'"'));
    let mut backslashes = 0usize;
    for unit in units {
        if unit == u16::from(b'\\') {
            backslashes += 1;
        } else {
            if unit == u16::from(b'"') {
                out.extend(std::iter::repeat_n(u16::from(b'\\'), backslashes + 1));
            }
            backslashes = 0;
        }
        out.push(unit);
    }
    out.extend(std::iter::repeat_n(u16::from(b'\\'), backslashes));
    out.push(u16::from(b'"'));
}

/// The agent's own token, restricted (no privileges but the bypass of traverse checking) and at low
/// integrity.
fn restricted_token() -> Result<OwnedHandle, String> {
    let mut token: HANDLE = std::ptr::null_mut();
    // SAFETY: our own process's token, into a local.
    if unsafe {
        OpenProcessToken(
            GetCurrentProcess(),
            TOKEN_DUPLICATE | TOKEN_ASSIGN_PRIMARY | TOKEN_QUERY | TOKEN_ADJUST_DEFAULT,
            &mut token,
        )
    } == 0
    {
        return Err(last_error("OpenProcessToken"));
    }
    let token = owned(token);
    let mut restricted: HANDLE = std::ptr::null_mut();
    // SAFETY: no SIDs or privileges are passed; the flag removes every privilege.
    if unsafe {
        CreateRestrictedToken(
            token.as_raw_handle() as HANDLE,
            DISABLE_MAX_PRIVILEGE,
            0,
            std::ptr::null(),
            0,
            std::ptr::null(),
            0,
            std::ptr::null(),
            &mut restricted,
        )
    } == 0
    {
        return Err(last_error("CreateRestrictedToken"));
    }
    let restricted = owned(restricted);
    let mut sid = [0u8; SECURITY_MAX_SID_SIZE as usize];
    let mut sid_size = SECURITY_MAX_SID_SIZE;
    // SAFETY: the buffer is SECURITY_MAX_SID_SIZE bytes, as passed.
    if unsafe {
        CreateWellKnownSid(
            WinLowLabelSid,
            std::ptr::null_mut(),
            sid.as_mut_ptr().cast(),
            &mut sid_size,
        )
    } == 0
    {
        return Err(last_error("CreateWellKnownSid"));
    }
    let label = TOKEN_MANDATORY_LABEL {
        Label: SID_AND_ATTRIBUTES {
            Sid: sid.as_mut_ptr().cast(),
            Attributes: SE_GROUP_INTEGRITY as u32,
        },
    };
    // SAFETY: the label points at the SID buffer, which outlives the call.
    if unsafe {
        SetTokenInformation(
            restricted.as_raw_handle() as HANDLE,
            TokenIntegrityLevel,
            (&label as *const TOKEN_MANDATORY_LABEL).cast(),
            size_of::<TOKEN_MANDATORY_LABEL>() as u32 + sid_size,
        )
    } == 0
    {
        return Err(last_error("SetTokenInformation(TokenIntegrityLevel)"));
    }
    Ok(restricted)
}

/// A job that kills what is in it when its handle closes, `memory_limit` for all of it, and lets
/// nothing break away.
fn job(memory_limit: usize) -> Result<OwnedHandle, String> {
    // SAFETY: an unnamed job with default security.
    let job = unsafe { CreateJobObjectW(std::ptr::null(), std::ptr::null()) };
    if job.is_null() {
        return Err(last_error("CreateJobObjectW"));
    }
    let job = owned(job);
    // SAFETY: zero is a valid JOBOBJECT_EXTENDED_LIMIT_INFORMATION.
    let mut limits: JOBOBJECT_EXTENDED_LIMIT_INFORMATION = unsafe { std::mem::zeroed() };
    limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        | JOB_OBJECT_LIMIT_JOB_MEMORY
        | JOB_OBJECT_LIMIT_DIE_ON_UNHANDLED_EXCEPTION;
    limits.JobMemoryLimit = memory_limit;
    // SAFETY: the structure of its class, of its size.
    if unsafe {
        SetInformationJobObject(
            job.as_raw_handle() as HANDLE,
            JobObjectExtendedLimitInformation,
            (&limits as *const JOBOBJECT_EXTENDED_LIMIT_INFORMATION).cast(),
            size_of::<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>() as u32,
        )
    } == 0
    {
        return Err(last_error("SetInformationJobObject"));
    }
    Ok(job)
}

/// An anonymous pipe: (our read end, the child's inheritable write end).
fn pipe() -> Result<(OwnedHandle, OwnedHandle), String> {
    let attributes = SECURITY_ATTRIBUTES {
        nLength: size_of::<SECURITY_ATTRIBUTES>() as u32,
        lpSecurityDescriptor: std::ptr::null_mut(),
        bInheritHandle: 1,
    };
    let (mut read, mut write): (HANDLE, HANDLE) = (std::ptr::null_mut(), std::ptr::null_mut());
    // SAFETY: two locals for the ends.
    if unsafe { CreatePipe(&mut read, &mut write, &attributes, 0) } == 0 {
        return Err(last_error("CreatePipe"));
    }
    let (read, write) = (owned(read), owned(write));
    // SAFETY: our end is not inherited.
    if unsafe { SetHandleInformation(read.as_raw_handle() as HANDLE, HANDLE_FLAG_INHERIT, 0) } == 0
    {
        return Err(last_error("SetHandleInformation"));
    }
    Ok((read, write))
}

/// Read a pipe to its end on a thread, keeping the first `limit` bytes.
fn drain(pipe: OwnedHandle, limit: u64) -> thread::JoinHandle<Vec<u8>> {
    thread::spawn(move || {
        let mut kept = Vec::new();
        let mut file = File::from(pipe);
        let _ = (&mut file).take(limit).read_to_end(&mut kept);
        let _ = std::io::copy(&mut file, &mut std::io::sink());
        kept
    })
}

/// A process attribute list holding one handle list.
struct AttributeList {
    buffer: Vec<usize>,
}

impl AttributeList {
    fn with_handles(handles: &[HANDLE]) -> Result<AttributeList, String> {
        let mut size = 0usize;
        // SAFETY: the documented size query (fails with ERROR_INSUFFICIENT_BUFFER).
        unsafe { InitializeProcThreadAttributeList(std::ptr::null_mut(), 1, 0, &mut size) };
        let mut buffer = vec![0usize; size.div_ceil(size_of::<usize>())];
        let list = buffer.as_mut_ptr() as LPPROC_THREAD_ATTRIBUTE_LIST;
        // SAFETY: a buffer of the size asked for.
        if unsafe { InitializeProcThreadAttributeList(list, 1, 0, &mut size) } == 0 {
            return Err(last_error("InitializeProcThreadAttributeList"));
        }
        let mut out = AttributeList { buffer };
        // SAFETY: the handle array outlives the list's use (the caller keeps it until
        // CreateProcessAsUserW returned).
        if unsafe {
            UpdateProcThreadAttribute(
                out.list(),
                0,
                PROC_THREAD_ATTRIBUTE_HANDLE_LIST as usize,
                handles.as_ptr().cast(),
                std::mem::size_of_val(handles),
                std::ptr::null_mut(),
                std::ptr::null(),
            )
        } == 0
        {
            return Err(last_error("UpdateProcThreadAttribute"));
        }
        Ok(out)
    }

    fn list(&mut self) -> LPPROC_THREAD_ATTRIBUTE_LIST {
        self.buffer.as_mut_ptr() as LPPROC_THREAD_ATTRIBUTE_LIST
    }
}

impl Drop for AttributeList {
    fn drop(&mut self) {
        // SAFETY: initialized in `with_handles`.
        unsafe { DeleteProcThreadAttributeList(self.list()) };
    }
}

/// Run `program` with `args` as the module describes, and collect what it printed.
pub fn run_restricted(
    program: &Path,
    args: &[OsString],
    timeout: Duration,
    memory_limit: usize,
) -> Result<Output, String> {
    let token = restricted_token()?;
    let job = job(memory_limit)?;
    let (stdout_read, stdout_write) = pipe()?;
    let (stderr_read, stderr_write) = pipe()?;
    let stdin = File::open("NUL").map_err(|error| format!("cannot open NUL: {error}"))?;
    let stdin = OwnedHandle::from(stdin);
    // SAFETY: the child's stdin is inherited.
    if unsafe {
        SetHandleInformation(
            stdin.as_raw_handle() as HANDLE,
            HANDLE_FLAG_INHERIT,
            HANDLE_FLAG_INHERIT,
        )
    } == 0
    {
        return Err(last_error("SetHandleInformation"));
    }
    let inherited: [HANDLE; 3] = [
        stdin.as_raw_handle() as HANDLE,
        stdout_write.as_raw_handle() as HANDLE,
        stderr_write.as_raw_handle() as HANDLE,
    ];
    let mut attributes = AttributeList::with_handles(&inherited)?;
    // SAFETY: zero is a valid STARTUPINFOEXW.
    let mut startup: STARTUPINFOEXW = unsafe { std::mem::zeroed() };
    startup.StartupInfo.cb = size_of::<STARTUPINFOEXW>() as u32;
    startup.StartupInfo.dwFlags = STARTF_USESTDHANDLES;
    startup.StartupInfo.hStdInput = inherited[0];
    startup.StartupInfo.hStdOutput = inherited[1];
    startup.StartupInfo.hStdError = inherited[2];
    startup.lpAttributeList = attributes.list();
    let mut command_line = Vec::new();
    quote(program.as_os_str(), &mut command_line);
    for arg in args {
        command_line.push(u16::from(b' '));
        quote(arg, &mut command_line);
    }
    command_line.push(0);
    let application = wide(program.as_os_str());
    // An empty Unicode environment block.
    let environment = [0u16, 0u16];
    // SAFETY: zero is a valid PROCESS_INFORMATION.
    let mut info: PROCESS_INFORMATION = unsafe { std::mem::zeroed() };
    // SAFETY: every pointer is to a live local; the command line is mutable as the call requires.
    let created = unsafe {
        CreateProcessAsUserW(
            token.as_raw_handle() as HANDLE,
            application.as_ptr(),
            command_line.as_mut_ptr(),
            std::ptr::null(),
            std::ptr::null(),
            1,
            CREATE_SUSPENDED
                | CREATE_UNICODE_ENVIRONMENT
                | EXTENDED_STARTUPINFO_PRESENT
                | CREATE_NO_WINDOW,
            environment.as_ptr().cast(),
            std::ptr::null(),
            &startup.StartupInfo,
            &mut info,
        )
    };
    if created == 0 {
        return Err(last_error(&format!("cannot run {}", program.display())));
    }
    let process = owned(info.hProcess);
    let main_thread = owned(info.hThread);
    // The child holds its ends now.
    drop((stdin, stdout_write, stderr_write, attributes));
    // SAFETY: our own job and our own suspended child.
    if unsafe {
        AssignProcessToJobObject(
            job.as_raw_handle() as HANDLE,
            process.as_raw_handle() as HANDLE,
        )
    } == 0
    {
        let error = last_error("AssignProcessToJobObject");
        // SAFETY: our own child, which never ran.
        unsafe { TerminateProcess(process.as_raw_handle() as HANDLE, 1) };
        return Err(error);
    }
    let stdout = drain(stdout_read, 1 << 20);
    let stderr = drain(stderr_read, 1 << 20);
    // SAFETY: the child's main thread, suspended at creation.
    unsafe { ResumeThread(main_thread.as_raw_handle() as HANDLE) };
    drop(main_thread);
    let millis = u32::try_from(timeout.as_millis()).unwrap_or(u32::MAX - 1);
    // SAFETY: our own process handle.
    let waited = unsafe { WaitForSingleObject(process.as_raw_handle() as HANDLE, millis) };
    let status = match waited {
        WAIT_OBJECT_0 => {
            let mut code = 0u32;
            // SAFETY: our own, exited process.
            if unsafe { GetExitCodeProcess(process.as_raw_handle() as HANDLE, &mut code) } == 0 {
                return Err(last_error("GetExitCodeProcess"));
            }
            Some(code)
        }
        WAIT_TIMEOUT => None,
        _ => {
            let error = last_error("WaitForSingleObject");
            // SAFETY: our own job.
            unsafe { TerminateJobObject(job.as_raw_handle() as HANDLE, 1) };
            return Err(error);
        }
    };
    // Anything still in the job (the child at the timeout, whatever it started) goes with it.
    // SAFETY: our own job.
    unsafe { TerminateJobObject(job.as_raw_handle() as HANDLE, 1) };
    drop(job);
    Ok(Output {
        status,
        stdout: stdout.join().unwrap_or_default(),
        stderr: stderr.join().unwrap_or_default(),
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::time::Instant;

    fn cmd() -> PathBuf {
        PathBuf::from(
            std::env::var_os("ComSpec").unwrap_or_else(|| r"C:\Windows\System32\cmd.exe".into()),
        )
    }

    fn run(args: &[&str], timeout: Duration) -> Output {
        let args: Vec<OsString> = args.iter().map(OsString::from).collect();
        run_restricted(&cmd(), &args, timeout, WinValidate::DEFAULT_MEMORY_LIMIT).unwrap()
    }

    #[test]
    fn arguments_are_quoted_as_the_c_runtime_reads_them() {
        let quoted = |arg: &str| {
            let mut out = Vec::new();
            quote(OsStr::new(arg), &mut out);
            String::from_utf16(&out).unwrap()
        };
        assert_eq!(quoted("validate"), "validate");
        assert_eq!(
            quoted(r"C:\Program Files\a.json"),
            r#""C:\Program Files\a.json""#
        );
        assert_eq!(quoted(r"C:\a b\"), r#""C:\a b\\""#);
        assert_eq!(quoted(""), r#""""#);
        assert_eq!(quoted(r#"a"b"#), r#""a\"b""#);
    }

    /// The child has an empty environment, low integrity and no privilege but
    /// SeChangeNotifyPrivilege.
    #[test]
    fn the_child_runs_restricted_with_an_empty_environment() {
        let output = run(&["/D", "/C", "set"], Duration::from_secs(30));
        let text = String::from_utf8_lossy(&output.stdout);
        assert!(!text.contains("PATH="), "{text}");
        assert!(!text.to_ascii_uppercase().contains("USERNAME="), "{text}");
        let whoami = r"C:\Windows\System32\whoami.exe";
        let groups = run_restricted(
            Path::new(whoami),
            &[OsString::from("/groups")],
            Duration::from_secs(30),
            WinValidate::DEFAULT_MEMORY_LIMIT,
        )
        .unwrap();
        let groups = String::from_utf8_lossy(&groups.stdout);
        assert!(groups.contains("Low Mandatory Level"), "{groups}");
        let privileges = run_restricted(
            Path::new(whoami),
            &[OsString::from("/priv")],
            Duration::from_secs(30),
            WinValidate::DEFAULT_MEMORY_LIMIT,
        )
        .unwrap();
        let privileges = String::from_utf8_lossy(&privileges.stdout);
        let named: Vec<&str> = privileges
            .lines()
            .filter_map(|line| line.split_whitespace().next())
            .filter(|word| word.starts_with("Se") && word.ends_with("Privilege"))
            .collect();
        assert_eq!(named, vec!["SeChangeNotifyPrivilege"], "{privileges}");
    }

    /// A child that does not finish is killed at the timeout, with what it started.
    #[test]
    fn a_child_that_hangs_is_killed_at_the_timeout() {
        let started = Instant::now();
        let output = run(
            &["/D", "/C", "for /L %i in (0,0,1) do @rem"],
            Duration::from_millis(500),
        );
        assert_eq!(output.status, None);
        assert!(started.elapsed() < Duration::from_secs(20));
        let done = run(&["/D", "/C", "exit 3"], Duration::from_secs(30));
        assert_eq!(done.status, Some(3));
    }
}
