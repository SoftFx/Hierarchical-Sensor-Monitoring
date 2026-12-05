//! `hsm-linux-probe-logs`: the root helper that runs the HSM Linux probe's Vector (#2040).
//!
//! Every 30 s it applies the host configuration when it changed, surveys the log files Vector
//! follows, deletes the delivered ones by the rule of ADR-0026 point 12 (every 5 minutes), and
//! replaces its status file, which the unprivileged probe posts as sensors. Logs go to stderr (the
//! journal). SIGTERM ends it between two passes, never inside a delete.
//!
//! ```text
//! hsm-linux-probe-logs [--host-configuration <path>] [--policy <path>] [--status <path>]
//!                      [--state-dir <path>] [--vector <path>] [--unit-folder <path>] [--once]
//! hsm-linux-probe-logs [--policy <path>] [--unit-folder <path>] --write-unit-drop-ins
//! ```
//!
//! `--write-unit-drop-ins` writes the two drop-ins made from the policy under the unit folder
//! (`/etc/systemd/system`): the helper unit's `ReadWritePaths=` for the deletion roots and the
//! folders Vector's unit sees (read roots, the journal, the Docker socket). The package's postinst
//! runs it; after editing the policy run it again, then `systemctl daemon-reload` and
//! `systemctl try-restart hsm-linux-probe-logs hsm-vector`. Until then every pass reports the
//! drop-ins as out of date.
//!
//! Vector sends its internal metrics to the helper over a unix socket in the state folder
//! (`metrics.sock`, group hsm-vector, 0660), the only way the helper confirms a reload.

#[cfg(target_os = "linux")]
fn main() -> std::process::ExitCode {
    linux::main()
}

#[cfg(not(target_os = "linux"))]
fn main() -> std::process::ExitCode {
    eprintln!("hsm-linux-probe-logs runs on Linux only");
    std::process::ExitCode::FAILURE
}

#[cfg(target_os = "linux")]
mod linux {
    use std::ffi::CString;
    use std::path::PathBuf;
    use std::process::ExitCode;
    use std::sync::atomic::{AtomicBool, Ordering};
    use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

    use hsm_linux_probe_logs::apply::{Applier, Layout, Timeouts, VectorValidate};
    use hsm_linux_probe_logs::deletion::{
        restore_from_journal, Deleter, CONVENTIONAL_ROOT, JOURNAL_FILE,
    };
    use hsm_linux_probe_logs::helper::{Helper, Settings};
    use hsm_linux_probe_logs::metrics::SocketMetrics;
    use hsm_linux_probe_logs::policy::{self, Policy};
    use hsm_linux_probe_logs::service::Systemd;
    use hsm_linux_probe_logs::status::{write_atomic, Status, DEFAULT_PATH};

    const DEFAULT_HOST_CONFIGURATION: &str =
        "/var/lib/hsm-linux-probe/product-logs/host-configuration.json";
    const DEFAULT_STATE_DIR: &str = "/var/lib/hsm-vector";
    const DEFAULT_VECTOR: &str = "/usr/lib/hsm-linux-probe/vector/vector";
    /// The probe's user, which writes the host configuration.
    const PROBE_USER: &str = "hsm-probe";
    /// Vector's own user (the package creates it); `vector validate` runs as it too.
    const VECTOR_USER: &str = "hsm-vector";
    const PASS: Duration = Duration::from_secs(30);
    const TICK: Duration = Duration::from_millis(500);

    static STOP: AtomicBool = AtomicBool::new(false);

    extern "C" fn on_signal(_: libc::c_int) {
        STOP.store(true, Ordering::SeqCst);
    }

    struct Args {
        host_configuration: PathBuf,
        policy: PathBuf,
        status: PathBuf,
        state_dir: PathBuf,
        vector: PathBuf,
        unit_folder: PathBuf,
        once: bool,
        write_unit_drop_ins: bool,
    }

    fn parse_args() -> Result<Args, String> {
        let mut args = Args {
            host_configuration: PathBuf::from(DEFAULT_HOST_CONFIGURATION),
            policy: PathBuf::from(policy::DEFAULT_PATH),
            status: PathBuf::from(DEFAULT_PATH),
            state_dir: PathBuf::from(DEFAULT_STATE_DIR),
            vector: PathBuf::from(DEFAULT_VECTOR),
            unit_folder: PathBuf::from(policy::DEFAULT_UNIT_FOLDER),
            once: false,
            write_unit_drop_ins: false,
        };
        let mut list = std::env::args().skip(1);
        while let Some(arg) = list.next() {
            let mut value = |name: &str| list.next().ok_or(format!("{name} needs a value"));
            match arg.as_str() {
                "--host-configuration" => args.host_configuration = value(&arg)?.into(),
                "--status" => args.status = value(&arg)?.into(),
                "--state-dir" => args.state_dir = value(&arg)?.into(),
                "--vector" => args.vector = value(&arg)?.into(),
                "--unit-folder" => args.unit_folder = value(&arg)?.into(),
                "--policy" => args.policy = value(&arg)?.into(),
                "--write-unit-drop-ins" => args.write_unit_drop_ins = true,
                "--once" => args.once = true,
                "--version" => {
                    println!("hsm-linux-probe-logs {}", env!("CARGO_PKG_VERSION"));
                    std::process::exit(0);
                }
                other => return Err(format!("unknown argument '{other}'")),
            }
        }
        Ok(args)
    }

    /// The uid and primary gid of a user, from the user database.
    fn user_of(user: &str) -> Option<(u32, u32)> {
        let name = CString::new(user).ok()?;
        // SAFETY: getpwnam reads a NUL-terminated name; the result is read at once, before any
        // other call can reuse its static buffer (the helper is single-threaded here).
        let entry = unsafe { libc::getpwnam(name.as_ptr()) };
        if entry.is_null() {
            None
        } else {
            // SAFETY: a non-null result points to a valid passwd record.
            Some(unsafe { ((*entry).pw_uid, (*entry).pw_gid) })
        }
    }

    /// `--write-unit-drop-ins`: the helper unit's writable deletion roots and the folders Vector's
    /// unit sees, from the policy.
    fn write_unit_drop_ins(policy_path: &std::path::Path, folder: &std::path::Path) -> ExitCode {
        let policy = match Policy::read_from(policy_path) {
            Ok(policy) => policy,
            Err(error) => {
                eprintln!("hsm-linux-probe-logs: {error}");
                return ExitCode::FAILURE;
            }
        };
        let mut code = ExitCode::SUCCESS;
        for (name, text) in policy.unit_drop_ins() {
            let path = folder.join(name);
            if let Some(parent) = path.parent() {
                let _ = std::fs::create_dir_all(parent);
            }
            if let Err(error) = write_atomic(&path, &text) {
                eprintln!(
                    "hsm-linux-probe-logs: cannot write {}: {error}",
                    path.display()
                );
                code = ExitCode::FAILURE;
            }
        }
        code
    }

    fn monotonic_ns() -> u64 {
        let mut now = libc::timespec {
            tv_sec: 0,
            tv_nsec: 0,
        };
        // SAFETY: clock_gettime writes into the timespec it is given.
        unsafe { libc::clock_gettime(libc::CLOCK_MONOTONIC, &mut now) };
        u64::try_from(now.tv_sec).unwrap_or(0) * 1_000_000_000
            + u64::try_from(now.tv_nsec).unwrap_or(0)
    }

    pub fn main() -> ExitCode {
        let args = match parse_args() {
            Ok(args) => args,
            Err(error) => {
                eprintln!("hsm-linux-probe-logs: {error}");
                return ExitCode::from(2);
            }
        };
        if cfg!(feature = "insecure-test-sinks") {
            eprintln!(
                "hsm-linux-probe-logs: built with insecure-test-sinks (plain HTTP sinks), for tests only"
            );
            return ExitCode::from(2);
        }
        if args.write_unit_drop_ins {
            return write_unit_drop_ins(&args.policy, &args.unit_folder);
        }
        let Some(vector_user) = user_of(VECTOR_USER) else {
            eprintln!(
                "hsm-linux-probe-logs: user {VECTOR_USER} does not exist (the package creates it)"
            );
            return ExitCode::from(2);
        };
        // SAFETY: the handler only stores to an atomic.
        let handler = on_signal as extern "C" fn(libc::c_int) as libc::sighandler_t;
        unsafe {
            libc::signal(libc::SIGTERM, handler);
            libc::signal(libc::SIGINT, handler);
        }
        let mut owners = vec![0];
        owners.extend(user_of(PROBE_USER).map(|(uid, _)| uid));
        let layout = Layout {
            state_dir: args.state_dir.clone(),
            vector_bin: args.vector.clone(),
            vector_user: Some(vector_user),
        };
        // Vector's metrics come over a socket in the state folder (root:hsm-vector 0750), from
        // Vector's user only: no port anyone could take first.
        let metrics_socket = layout.metrics_socket();
        let metrics = match std::fs::create_dir_all(&args.state_dir)
            .map_err(|error| format!("cannot create {}: {error}", args.state_dir.display()))
        {
            Ok(()) => {
                SocketMetrics::listen(&metrics_socket, Some(vector_user.1), Some(vector_user.0))
            }
            Err(error) => Err(error),
        };
        let metrics = match metrics {
            Ok(metrics) => metrics,
            Err(error) => {
                eprintln!("hsm-linux-probe-logs: {error}");
                return ExitCode::FAILURE;
            }
        };
        let applier = Applier {
            validator: VectorValidate {
                binary: layout.vector_bin.clone(),
                run_as: Some(vector_user),
                timeout: VectorValidate::DEFAULT_TIMEOUT,
            },
            service: Systemd::default(),
            metrics,
            layout,
            timeouts: Timeouts::default(),
        };
        let settings = Settings {
            host_configuration: args.host_configuration.clone(),
            policy: args.policy.clone(),
            unit_folder: Some(args.unit_folder.clone()),
            owners,
            deletion_period: Duration::from_secs(300),
            retry_period: Duration::from_secs(300),
        };
        let journal = args.state_dir.join(JOURNAL_FILE);
        // The policy at start, for the journal; every pass reads it again.
        let start_policy = Policy::read_from(&args.policy);
        let deleter = Deleter::new(
            start_policy.clone().unwrap_or_default(),
            CONVENTIONAL_ROOT,
            "/proc",
            &journal,
        );
        let mut helper = Helper::new(applier, deleter, settings);
        eprintln!(
            "hsm-linux-probe-logs {}: {} -> {} (policy {}, Vector state {}, metrics {})",
            env!("CARGO_PKG_VERSION"),
            args.host_configuration.display(),
            args.status.display(),
            args.policy.display(),
            args.state_dir.display(),
            metrics_socket.display(),
        );
        match &start_policy {
            Ok(policy) => {
                for message in restore_from_journal(&journal, policy) {
                    eprintln!("hsm-linux-probe-logs: {message}");
                }
            }
            Err(error) => eprintln!(
                "hsm-linux-probe-logs: {error}; {} is left for a start with a good policy",
                journal.display()
            ),
        }
        let mut last_problems: Vec<String> = Vec::new();
        loop {
            let wall_ms = SystemTime::now()
                .duration_since(UNIX_EPOCH)
                .map(|d| i64::try_from(d.as_millis()).unwrap_or(i64::MAX))
                .unwrap_or(0);
            let mut status = Status::new(monotonic_ns(), wall_ms);
            helper.pass(SystemTime::now(), Instant::now(), &mut status, None);
            if status.problems != last_problems {
                for problem in &status.problems {
                    eprintln!("hsm-linux-probe-logs: {problem}");
                }
                if status.problems.is_empty() && !last_problems.is_empty() {
                    eprintln!("hsm-linux-probe-logs: recovered");
                }
                last_problems.clone_from(&status.problems);
            }
            if let Err(error) = write_atomic(&args.status, &status.render()) {
                eprintln!(
                    "hsm-linux-probe-logs: cannot write {}: {error}",
                    args.status.display()
                );
            }
            if args.once {
                return ExitCode::SUCCESS;
            }
            let next = Instant::now() + PASS;
            while Instant::now() < next {
                if STOP.load(Ordering::SeqCst) {
                    eprintln!("hsm-linux-probe-logs: stopping");
                    return ExitCode::SUCCESS;
                }
                std::thread::sleep(TICK);
            }
        }
    }
}
