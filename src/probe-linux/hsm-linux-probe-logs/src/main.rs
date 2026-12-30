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
//! hsm-linux-probe-logs [--policy <path>] [--unit-folder <path>] --allow-folder <folder>
//! hsm-linux-probe-logs [--policy <path>] [--unit-folder <path>] --allow-system-log
//! hsm-linux-probe-logs --add-product-key   (the key on stdin)
//! hsm-linux-probe-logs [--policy <path>] --prepare-view read|delete
//! hsm-linux-probe-logs --clear-view read|delete
//! hsm-linux-probe-logs [--host-configuration <path>] [--policy <path>] [--state-dir <path>]
//!                      [--vector <path>] --explain
//! ```
//!
//! `--explain` prints to stdout what the next deletion pass would do with every log file and why
//! (`hsm_linux_probe_logs::explain`), and changes nothing: no rename, no delete, no journal, no
//! status file, nothing of Vector's. It needs root, as the service does, to read every file and
//! `/proc`; it exits 0 whatever it finds.
//!
//! `--write-unit-drop-ins` writes the two drop-ins made from the policy under the unit folder
//! (`/etc/systemd/system`): the helper unit's writable deletion roots and the folders Vector's
//! unit sees (read roots, the journal, the Docker socket), both bound from the views root prepares.
//! The package's postinst runs it; after editing the policy run it again, then `systemctl
//! daemon-reload` and `systemctl try-restart hsm-linux-probe-logs hsm-vector`. Until then every
//! pass reports the drop-ins as out of date.
//!
//! `--allow-folder <folder>` (#2118 part 7) is the one action that allows Vector to read a folder
//! on this host, run by its administrator: it adds the folder to `readRoots` of the policy
//! (unless a root already covers it; the rest of the file is kept, the file replaced atomically),
//! writes the drop-ins, and runs `systemctl daemon-reload` and `systemctl try-restart
//! hsm-linux-probe-logs hsm-vector`. Vector needs no file permission for it: it reads through
//! `CAP_DAC_READ_SEARCH`, and what it reads is cut down to the roots its unit binds. A folder that
//! does not exist, or that another user could replace (the view would leave it out), is refused.
//! It needs root.
//!
//! `--allow-system-log` allows Vector to read the computer's own log, run by its administrator: it
//! adds `*` (the whole journal, kernel lines included) to `journaldUnits` of the policy, then goes on
//! as `--allow-folder` does: the rest of the file is kept, the drop-ins written, the units restarted.
//! Without it the helper refuses the system log of the server's configuration and nothing else. It
//! needs root.
//!
//! `--add-product-key` (#2118 part 6a) lets this host's agent serve one more product: it reads
//! the product's access key from stdin (a prompt that does not echo it when stdin is a terminal;
//! never from the command line, which other users can see), adds it on a line of its own to
//! `/etc/credstore/hsm-linux-probe.product-keys` (root's, `0400`, replaced atomically; the rest of
//! the file is kept; `/etc/credstore` is made root's `0700` when there is none), which the probe's
//! unit hands to the probe as the credential `product-keys` (as its access key), and runs
//! `systemctl try-restart hsm-linux-probe`: the probe reads the copy systemd makes at its start. A
//! key already there changes nothing; what is not a key, the agent's own key and a 21st key are
//! refused. Nothing it prints holds the key. It needs root.
//!
//! `--prepare-view` and `--clear-view` are the `ExecStart=` and `ExecStop=` of
//! `hsm-vector-view.service` and `hsm-linux-probe-logs-view.service`, which each unit requires: the
//! binds of the policy's roots under `/run/hsm-linux-probe-view` (`hsm_linux_probe_logs::view`).
//!
//! Vector sends its internal metrics to the helper over a unix socket in the folder it shares with
//! Vector (`shared/metrics.sock`, group hsm-vector, 0660), the only way the helper confirms a
//! reload.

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
    use hsm_linux_probe_logs::deletion::{Deleter, CONVENTIONAL_ROOT, JOURNAL_FILE};
    use hsm_linux_probe_logs::explain;
    use hsm_linux_probe_logs::helper::{Helper, Settings};
    use hsm_linux_probe_logs::metrics::SocketMetrics;
    use hsm_linux_probe_logs::platform::Platform;
    use hsm_linux_probe_logs::policy::{self, Allowed, Policy, ViewKind};
    use hsm_linux_probe_logs::product_keys::{self, Added};
    use hsm_linux_probe_logs::service::Systemd;
    use hsm_linux_probe_logs::status::{write_atomic, Status, DEFAULT_PATH};
    use hsm_linux_probe_logs::view;

    const DEFAULT_HOST_CONFIGURATION: &str =
        "/var/lib/hsm-linux-probe/product-logs/host-configuration.json";
    const DEFAULT_STATE_DIR: &str = "/var/lib/hsm-vector";
    const DEFAULT_VECTOR: &str = "/usr/lib/hsm-linux-probe/vector/vector";
    /// The probe's user, which writes the host configuration.
    const PROBE_USER: &str = "hsm-probe";
    /// Vector's own user (the package creates it).
    const VECTOR_USER: &str = "hsm-vector";
    /// The user `vector validate` runs as (the package creates it, in Vector's group so that it
    /// reads the staged files): not Vector's uid, so Vector can never reach the validate process
    /// (`/proc/<pid>/root` of a process of its own uid would show the helper's view of the host).
    const VALIDATE_USER: &str = "hsm-vector-validate";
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
        prepare_view: Option<ViewKind>,
        clear_view: Option<ViewKind>,
        explain: bool,
        allow_folder: Option<String>,
        allow_system_log: bool,
        add_product_key: bool,
    }

    fn parse_args() -> Result<Args, String> {
        parse_args_from(std::env::args().skip(1))
    }

    /// The arguments after the program name.
    fn parse_args_from(list: impl IntoIterator<Item = String>) -> Result<Args, String> {
        let mut args = Args {
            host_configuration: PathBuf::from(DEFAULT_HOST_CONFIGURATION),
            policy: PathBuf::from(policy::DEFAULT_PATH),
            status: PathBuf::from(DEFAULT_PATH),
            state_dir: PathBuf::from(DEFAULT_STATE_DIR),
            vector: PathBuf::from(DEFAULT_VECTOR),
            unit_folder: PathBuf::from(policy::DEFAULT_UNIT_FOLDER),
            once: false,
            write_unit_drop_ins: false,
            prepare_view: None,
            clear_view: None,
            explain: false,
            allow_folder: None,
            allow_system_log: false,
            add_product_key: false,
        };
        let mut list = list.into_iter();
        while let Some(arg) = list.next() {
            let mut value = |name: &str| list.next().ok_or(format!("{name} needs a value"));
            match arg.as_str() {
                "--prepare-view" | "--clear-view" => {
                    let kind = value(&arg)?;
                    let kind = ViewKind::parse(&kind)
                        .ok_or(format!("{arg}: '{kind}' is not read or delete"))?;
                    if arg == "--prepare-view" {
                        args.prepare_view = Some(kind);
                    } else {
                        args.clear_view = Some(kind);
                    }
                }
                "--host-configuration" => args.host_configuration = value(&arg)?.into(),
                "--status" => args.status = value(&arg)?.into(),
                "--state-dir" => args.state_dir = value(&arg)?.into(),
                "--vector" => args.vector = value(&arg)?.into(),
                "--unit-folder" => args.unit_folder = value(&arg)?.into(),
                "--policy" => args.policy = value(&arg)?.into(),
                "--write-unit-drop-ins" => args.write_unit_drop_ins = true,
                "--allow-folder" => args.allow_folder = Some(value(&arg)?),
                "--allow-system-log" => args.allow_system_log = true,
                "--add-product-key" => args.add_product_key = true,
                "--once" => args.once = true,
                "--explain" => args.explain = true,
                "--version" => {
                    println!("hsm-linux-probe-logs {}", env!("CARGO_PKG_VERSION"));
                    std::process::exit(0);
                }
                other => return Err(format!("unknown argument '{other}'")),
            }
        }
        // The other modes are dispatched first and change the host: --explain with one of them
        // would run it, not explain.
        let others = [
            ("--write-unit-drop-ins", args.write_unit_drop_ins),
            ("--prepare-view", args.prepare_view.is_some()),
            ("--clear-view", args.clear_view.is_some()),
            ("--allow-folder", args.allow_folder.is_some()),
            ("--allow-system-log", args.allow_system_log),
            ("--add-product-key", args.add_product_key),
        ];
        if args.explain {
            if let Some((other, _)) = others.iter().find(|(_, set)| *set) {
                return Err(format!(
                    "--explain only reads and cannot be combined with {other}"
                ));
            }
        }
        if args.allow_folder.is_some() {
            if let Some((other, _)) = others[..3].iter().find(|(_, set)| *set) {
                return Err(format!("--allow-folder cannot be combined with {other}"));
            }
        }
        if args.allow_system_log {
            if let Some((other, _)) = others[..4].iter().find(|(_, set)| *set) {
                return Err(format!(
                    "--allow-system-log cannot be combined with {other}"
                ));
            }
        }
        if args.add_product_key {
            if let Some((other, _)) = others[..5].iter().find(|(_, set)| *set) {
                return Err(format!("--add-product-key cannot be combined with {other}"));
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
        // Written whatever the roots are like (the drop-ins follow the policy alone); a root
        // another user could replace is reported, and its view leaves it out at every start.
        for problem in view::root_problems(&policy) {
            eprintln!("hsm-linux-probe-logs: {problem}");
        }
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

    /// `--allow-folder`: the folder added to `readRoots` (`policy::allow_read_root`, the edit the
    /// Windows agent makes too), the drop-ins written, systemd told. What it did goes to stdout.
    fn allow_folder(
        policy_path: &std::path::Path,
        unit_folder: &std::path::Path,
        folder: &str,
    ) -> ExitCode {
        let fail = |message: String| {
            eprintln!("hsm-linux-probe-logs: {message}");
            ExitCode::FAILURE
        };
        // SAFETY: geteuid has no preconditions.
        if unsafe { libc::geteuid() } != 0 {
            return fail(format!(
                "--allow-folder changes {} and the systemd units: run it as root (sudo hsm-linux-probe-logs --allow-folder {folder})",
                policy_path.display()
            ));
        }
        let text = match policy::read_text_from(policy_path) {
            Ok(text) => text,
            Err(error) => return fail(format!("{error}; nothing was changed")),
        };
        let allowed = match policy::allow_read_root(
            text.as_deref().unwrap_or("{}"),
            Platform::linux(),
            folder,
        ) {
            Ok(allowed) => allowed,
            Err(error) => return fail(error),
        };
        let folder = match &allowed {
            Allowed::Added { folder, .. } | Allowed::Covered { folder, .. } => folder.clone(),
        };
        // What Vector's view will bind: a folder that is not there, or that another user could
        // replace, would be left out of it (and reported on every pass), so it is refused here.
        match view::open_root(&folder) {
            Ok(Some(_)) => {}
            Ok(None) => {
                return fail(format!(
                    "'{}' does not exist: create it first; nothing was changed",
                    folder.display()
                ))
            }
            Err(why) => {
                return fail(format!(
                    "Vector could not see '{}': {why}; nothing was changed",
                    folder.display()
                ))
            }
        }
        match &allowed {
            Allowed::Covered { root, .. } => {
                println!(
                    "'{}' is already allowed: it is under '{}' of readRoots in {}",
                    folder.display(),
                    root.display(),
                    policy_path.display()
                );
                let current = match Policy::read_from(policy_path) {
                    Ok(policy) => policy,
                    Err(error) => return fail(error),
                };
                if current.stale_drop_ins(unit_folder).is_empty() {
                    println!("the unit drop-ins match it: nothing to do");
                    return ExitCode::SUCCESS;
                }
            }
            Allowed::Added { text, .. } => {
                if let Err(error) = write_policy(policy_path, text) {
                    return fail(format!(
                        "cannot write {}: {error}; nothing was changed",
                        policy_path.display()
                    ));
                }
                println!(
                    "added '{}' to readRoots in {}",
                    folder.display(),
                    policy_path.display()
                );
            }
        }
        if let Err(error) = take_effect(policy_path, unit_folder, "the folder is in the policy") {
            return fail(error);
        }
        println!(
            "Vector reads '{}' and every folder below it from now on, through its CAP_DAC_READ_SEARCH: no file permission was changed",
            folder.display()
        );
        ExitCode::SUCCESS
    }

    /// The drop-ins written from the policy and systemd told, after `done` was put into the policy.
    fn take_effect(
        policy_path: &std::path::Path,
        unit_folder: &std::path::Path,
        done: &str,
    ) -> Result<(), String> {
        if write_unit_drop_ins(policy_path, unit_folder) != ExitCode::SUCCESS {
            return Err(format!("{done}, the unit drop-ins are not written"));
        }
        println!(
            "wrote the unit drop-ins under {} (what Vector's unit sees of the host)",
            unit_folder.display()
        );
        for command in [
            &["daemon-reload"][..],
            &["try-restart", "hsm-linux-probe-logs", "hsm-vector"],
        ] {
            let shown = format!("systemctl {}", command.join(" "));
            let outcome = match std::process::Command::new("systemctl")
                .args(command)
                .status()
            {
                Ok(status) if status.success() => Ok(()),
                Ok(status) => Err(format!("{shown} failed ({status})")),
                Err(error) => Err(format!("cannot run {shown}: {error}")),
            };
            match outcome {
                Ok(()) => println!("ran {shown}"),
                Err(error) => {
                    return Err(format!(
                        "{error}: {done}; run `systemctl daemon-reload` and \
                         `systemctl try-restart hsm-linux-probe-logs hsm-vector` for Vector to see it"
                    ))
                }
            }
        }
        Ok(())
    }

    /// `--allow-system-log`: `*` added to `journaldUnits` (`policy::allow_system_log`), the drop-ins
    /// written, systemd told. What it did goes to stdout.
    fn allow_system_log(policy_path: &std::path::Path, unit_folder: &std::path::Path) -> ExitCode {
        let fail = |message: String| {
            eprintln!("hsm-linux-probe-logs: {message}");
            ExitCode::FAILURE
        };
        // SAFETY: geteuid has no preconditions.
        if unsafe { libc::geteuid() } != 0 {
            return fail(format!(
                "--allow-system-log changes {} and the systemd units: run it as root (sudo hsm-linux-probe-logs --allow-system-log)",
                policy_path.display()
            ));
        }
        let text = match policy::read_text_from(policy_path) {
            Ok(text) => text,
            Err(error) => return fail(format!("{error}; nothing was changed")),
        };
        match policy::allow_system_log(text.as_deref().unwrap_or("{}"), Platform::linux()) {
            Err(error) => return fail(error),
            Ok(None) => {
                println!(
                    "the system log is already allowed in {}",
                    policy_path.display()
                );
                let current = match Policy::read_from(policy_path) {
                    Ok(policy) => policy,
                    Err(error) => return fail(error),
                };
                if current.stale_drop_ins(unit_folder).is_empty() {
                    println!("the unit drop-ins match it: nothing to do");
                    return ExitCode::SUCCESS;
                }
            }
            Ok(Some(text)) => {
                if let Err(error) = write_policy(policy_path, &text) {
                    return fail(format!(
                        "cannot write {}: {error}; nothing was changed",
                        policy_path.display()
                    ));
                }
                println!(
                    "added '{}' to journaldUnits in {}",
                    policy::WHOLE_JOURNAL,
                    policy_path.display()
                );
            }
        }
        if let Err(error) = take_effect(policy_path, unit_folder, "the system log is in the policy")
        {
            return fail(error);
        }
        println!("Vector may read the whole journal of this computer, kernel lines included, from now on");
        ExitCode::SUCCESS
    }

    /// The policy file replaced atomically. The file it replaces keeps its mode and owner (a 0600 policy
    /// stays 0600); a new one is 0644, as the package writes it, and the caller's (root's).
    fn write_policy(path: &std::path::Path, text: &str) -> std::io::Result<()> {
        use std::io::Write;
        use std::os::unix::fs::{MetadataExt, OpenOptionsExt, PermissionsExt};
        let kept = match std::fs::symlink_metadata(path) {
            Ok(meta) if meta.file_type().is_file() => {
                Some((meta.mode() & 0o7777, meta.uid(), meta.gid()))
            }
            Ok(_) => {
                return Err(std::io::Error::other(
                    "it is not a regular file (a link or a folder)",
                ))
            }
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => None,
            Err(error) => return Err(error),
        };
        let mode = kept.map_or(0o644, |(mode, _, _)| mode);
        let mut name = path.file_name().unwrap_or_default().to_os_string();
        name.push(".allow-folder.tmp");
        let temp = path.with_file_name(name);
        let _ = std::fs::remove_file(&temp);
        let written = std::fs::OpenOptions::new()
            .write(true)
            .create_new(true)
            .mode(0o600)
            .custom_flags(libc::O_NOFOLLOW)
            .open(&temp)
            .and_then(|mut file| {
                // The owner, then the mode, before the text: neither is left to the umask, and the text is
                // never readable by more than the file it replaces was.
                if let Some((_, uid, gid)) = kept {
                    std::os::unix::fs::fchown(&file, Some(uid), Some(gid))?;
                }
                file.set_permissions(std::fs::Permissions::from_mode(mode))?;
                file.write_all(text.as_bytes())?;
                file.sync_all()
            })
            .and_then(|()| std::fs::rename(&temp, path));
        written.inspect_err(|_| {
            let _ = std::fs::remove_file(&temp);
        })
    }

    /// Why a credential store with this owner and mode must not hold the keys (`None`: it may).
    /// It must be `owner`'s (root's) and neither its group nor others may write it: whoever can
    /// write the folder can replace the file in it. A root `0700` or `0750` store is fine.
    fn store_problem(uid: u32, mode: u32, owner: u32) -> Option<String> {
        if uid != owner {
            return Some(format!(
                "it belongs to uid {uid}, not to root: whoever owns it can replace the keys"
            ));
        }
        if mode & 0o022 != 0 {
            return Some(format!(
                "its mode is {:o}: its group or others may write it, and so replace the keys \
                 (make it root's 0700: chmod 0700)",
                mode & 0o7777
            ));
        }
        None
    }

    /// systemd's credential store, opened without following a link: made `0700` when there is
    /// none, refused unless a folder `owner` owns that neither its group nor others may write
    /// ([`store_problem`]). One that passes is left as it is. The file is then written relative to
    /// this handle, so nothing put in the path's place after the check is written through.
    fn open_store(store: &std::path::Path, owner: u32) -> std::io::Result<std::os::fd::OwnedFd> {
        use std::os::fd::FromRawFd;
        use std::os::unix::ffi::OsStrExt;
        use std::os::unix::fs::{DirBuilderExt, MetadataExt};
        match std::fs::DirBuilder::new().mode(0o700).create(store) {
            Ok(()) => {}
            Err(error) if error.kind() == std::io::ErrorKind::AlreadyExists => {}
            Err(error) => return Err(error),
        }
        let path = CString::new(store.as_os_str().as_bytes())
            .map_err(|_| std::io::Error::other("the path holds a NUL"))?;
        // SAFETY: a NUL-terminated path; the descriptor is owned below.
        let fd = unsafe {
            libc::open(
                path.as_ptr(),
                libc::O_RDONLY | libc::O_DIRECTORY | libc::O_NOFOLLOW | libc::O_CLOEXEC,
            )
        };
        if fd < 0 {
            let error = std::io::Error::last_os_error();
            return Err(
                if error.raw_os_error() == Some(libc::ELOOP)
                    || error.raw_os_error() == Some(libc::ENOTDIR)
                {
                    std::io::Error::other("it is not a folder (a link or a file)")
                } else {
                    error
                },
            );
        }
        // SAFETY: a descriptor just opened, owned from here.
        let dir = unsafe { std::os::fd::OwnedFd::from_raw_fd(fd) };
        let meta = std::fs::File::from(dir.try_clone()?).metadata()?;
        match store_problem(meta.uid(), meta.mode(), owner) {
            Some(problem) => Err(std::io::Error::other(problem)),
            None => Ok(dir),
        }
    }

    fn at_name(name: &str) -> std::io::Result<CString> {
        if name.is_empty() || name.contains('/') {
            return Err(std::io::Error::other("not a file name"));
        }
        CString::new(name).map_err(|_| std::io::Error::other("the name holds a NUL"))
    }

    /// The key from stdin: one line, at most 1 KiB, read without echo when stdin is a terminal.
    fn read_key_from_stdin() -> std::io::Result<String> {
        use std::io::{BufRead, Read};
        // SAFETY: isatty has no preconditions.
        let terminal = unsafe { libc::isatty(0) } == 1;
        let mut saved: Option<libc::termios> = None;
        if terminal {
            eprint!("The access key of the other product (not shown): ");
            // SAFETY: tcgetattr fills the zeroed termios it is given; tcsetattr reads it.
            unsafe {
                let mut mode: libc::termios = std::mem::zeroed();
                if libc::tcgetattr(0, &mut mode) == 0 {
                    saved = Some(mode);
                    mode.c_lflag &= !libc::ECHO;
                    libc::tcsetattr(0, libc::TCSANOW, &mode);
                }
            }
        }
        let mut line = String::new();
        let read = std::io::stdin().lock().take(1024).read_line(&mut line);
        if let Some(mode) = saved {
            // SAFETY: the termios read above, put back.
            unsafe { libc::tcsetattr(0, libc::TCSANOW, &mode) };
            eprintln!();
        }
        read.map(|_| line)
    }

    /// The keys file `name` in the store `store` replaced atomically: the caller's (root's), mode
    /// 0400 from its creation. The store is checked and opened by [`open_store`] right before, and
    /// the temporary file is made and renamed relative to that handle, never through a link. What
    /// is in place must be a regular file.
    fn write_keys_file(
        store: &std::path::Path,
        name: &str,
        text: &str,
        owner: u32,
    ) -> std::io::Result<()> {
        use std::io::Write;
        use std::os::fd::{AsRawFd, FromRawFd};
        use std::os::unix::fs::PermissionsExt;
        let dir = open_store(store, owner)?;
        let target = at_name(name)?;
        let temp = at_name(&format!("{name}.add-product-key.tmp"))?;
        // SAFETY: a zeroed stat that fstatat fills.
        let mut stat: libc::stat = unsafe { std::mem::zeroed() };
        // SAFETY: an open directory, a NUL-terminated name, a stat to fill.
        let found = unsafe {
            libc::fstatat(
                dir.as_raw_fd(),
                target.as_ptr(),
                &mut stat,
                libc::AT_SYMLINK_NOFOLLOW,
            )
        };
        if found == 0 && stat.st_mode & libc::S_IFMT != libc::S_IFREG {
            return Err(std::io::Error::other(
                "it is not a regular file (a link or a folder)",
            ));
        }
        if found != 0 {
            let error = std::io::Error::last_os_error();
            if error.kind() != std::io::ErrorKind::NotFound {
                return Err(error);
            }
        }
        // SAFETY: an open directory and a NUL-terminated name; a stale temp file goes.
        unsafe { libc::unlinkat(dir.as_raw_fd(), temp.as_ptr(), 0) };
        // SAFETY: as above; the descriptor is owned below.
        let fd = unsafe {
            libc::openat(
                dir.as_raw_fd(),
                temp.as_ptr(),
                libc::O_WRONLY | libc::O_CREAT | libc::O_EXCL | libc::O_NOFOLLOW | libc::O_CLOEXEC,
                0o400 as libc::c_uint,
            )
        };
        if fd < 0 {
            return Err(std::io::Error::last_os_error());
        }
        // SAFETY: a descriptor just opened, owned from here.
        let mut file = unsafe { std::fs::File::from_raw_fd(fd) };
        let written = (|| {
            // The umask may only narrow 0400; set it anyway, before the text.
            file.set_permissions(std::fs::Permissions::from_mode(0o400))?;
            file.write_all(text.as_bytes())?;
            file.sync_all()?;
            // SAFETY: the open directory both times, NUL-terminated names.
            let renamed = unsafe {
                libc::renameat(
                    dir.as_raw_fd(),
                    temp.as_ptr(),
                    dir.as_raw_fd(),
                    target.as_ptr(),
                )
            };
            if renamed != 0 {
                return Err(std::io::Error::last_os_error());
            }
            std::fs::File::from(dir.try_clone()?).sync_all()
        })();
        if written.is_err() {
            // SAFETY: as above.
            unsafe { libc::unlinkat(dir.as_raw_fd(), temp.as_ptr(), 0) };
        }
        written
    }

    /// The keys file as text, `""` when there is none. What was read is overwritten on every way
    /// out but the text handed back, which the caller wipes.
    fn read_keys_file(keys_file: &std::path::Path) -> Result<String, String> {
        match std::fs::read(keys_file) {
            Ok(bytes) => String::from_utf8(bytes).map_err(|error| {
                product_keys::wipe_bytes(&mut error.into_bytes());
                format!(
                    "{} is not UTF-8 text; nothing was changed",
                    keys_file.display()
                )
            }),
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => Ok(String::new()),
            Err(error) => Err(format!(
                "cannot read {}: {error}; nothing was changed",
                keys_file.display()
            )),
        }
    }

    /// The keys file with `key` added: what to write (None: the key is there already), and the
    /// line. Every text that held a key is overwritten here but the new file's, which the caller
    /// wipes.
    fn keys_file_with(
        keys_file: &std::path::Path,
        key: &mut String,
        own: &mut String,
    ) -> Result<(Option<String>, usize), String> {
        let existing = read_keys_file(keys_file);
        let added = existing
            .as_ref()
            .map_err(String::clone)
            .and_then(|existing| {
                product_keys::add_key(existing, key, Some(own.trim()))
                    .map_err(|error| format!("{}: {error}", keys_file.display()))
            });
        if let Ok(mut existing) = existing {
            product_keys::wipe(&mut existing);
        }
        product_keys::wipe(key);
        product_keys::wipe(own);
        match added? {
            Added::Present { line } => Ok((None, line)),
            Added::Added { line, text } => Ok((Some(text), line)),
        }
    }

    /// `--add-product-key`: the key from stdin added to the keys file in systemd's credential
    /// store, the probe restarted to read it. Nothing it prints holds the key.
    fn add_product_key(keys_file: &std::path::Path, own_key_file: &std::path::Path) -> ExitCode {
        let fail = |message: String| {
            eprintln!("hsm-linux-probe-logs: {message}");
            ExitCode::FAILURE
        };
        // SAFETY: geteuid has no preconditions.
        if unsafe { libc::geteuid() } != 0 {
            return fail(format!(
                "--add-product-key changes {}: run it as root (sudo hsm-linux-probe-logs --add-product-key)",
                keys_file.display()
            ));
        }
        let mut key = match read_key_from_stdin() {
            Ok(key) => key,
            Err(error) => return fail(format!("cannot read the key from stdin: {error}")),
        };
        let mut own = std::fs::read_to_string(own_key_file).unwrap_or_default();
        let (text, line) = match keys_file_with(keys_file, &mut key, &mut own) {
            Ok(edit) => edit,
            Err(error) => return fail(error),
        };
        let Some(mut text) = text else {
            println!(
                "the key is already on line {line} of {}; nothing to do",
                keys_file.display()
            );
            return ExitCode::SUCCESS;
        };
        let store = keys_file.parent().unwrap_or(std::path::Path::new("/"));
        let name = keys_file
            .file_name()
            .and_then(|name| name.to_str())
            .unwrap_or_default();
        let written = write_keys_file(store, name, &text, 0);
        product_keys::wipe(&mut text);
        if let Err(error) = written {
            return fail(format!(
                "cannot write {}: {error}; nothing was changed",
                keys_file.display()
            ));
        }
        println!(
            "added the key on line {line} of {} (root's, mode 0400)",
            keys_file.display()
        );
        // The probe reads the copy systemd makes when it starts (LoadCredential=): a restart.
        let shown = "systemctl try-restart hsm-linux-probe";
        let restarted = match std::process::Command::new("systemctl")
            .args(["try-restart", "hsm-linux-probe"])
            .status()
        {
            Ok(status) if status.success() => Ok(()),
            Ok(status) => Err(format!("{shown} failed ({status})")),
            Err(error) => Err(format!("cannot run {shown}: {error}")),
        };
        if let Err(error) = restarted {
            return fail(format!(
                "{error}: the key is in the file; restart the probe for it to read it"
            ));
        }
        println!("ran {shown}");
        println!(
            "the probe checks the keys against the server now (with productLogs on): see \
             Product logs/Other products"
        );
        ExitCode::SUCCESS
    }

    /// `--prepare-view`: the binds of the policy's roots for one unit, before it starts. A root
    /// left out is reported and the unit starts without it; only a view folder that cannot be
    /// made fails (the unit then does not start).
    fn prepare_view(policy_path: &std::path::Path, kind: ViewKind) -> ExitCode {
        let policy = match Policy::read_from(policy_path) {
            Ok(policy) => policy,
            Err(error) => {
                // No good policy: an empty view, so the unit sees no root at all.
                eprintln!(
                    "hsm-linux-probe-logs: {error}; the {} view is empty",
                    kind.name()
                );
                for note in view::clear(view::default_dir(), kind) {
                    eprintln!("hsm-linux-probe-logs: {note}");
                }
                return ExitCode::SUCCESS;
            }
        };
        match view::prepare(view::default_dir(), kind, &policy, user_of(VECTOR_USER)) {
            Ok(notes) => {
                for note in notes {
                    eprintln!("hsm-linux-probe-logs: {} view: {note}", kind.name());
                }
                ExitCode::SUCCESS
            }
            Err(error) => {
                eprintln!("hsm-linux-probe-logs: {} view: {error}", kind.name());
                ExitCode::FAILURE
            }
        }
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
        if args.allow_system_log {
            return allow_system_log(&args.policy, &args.unit_folder);
        }
        if let Some(folder) = &args.allow_folder {
            return allow_folder(&args.policy, &args.unit_folder, folder);
        }
        if args.add_product_key {
            return add_product_key(
                std::path::Path::new(product_keys::LINUX_FILE),
                std::path::Path::new(product_keys::LINUX_ACCESS_KEY),
            );
        }
        if args.write_unit_drop_ins {
            return write_unit_drop_ins(&args.policy, &args.unit_folder);
        }
        if let Some(kind) = args.prepare_view {
            return prepare_view(&args.policy, kind);
        }
        if let Some(kind) = args.clear_view {
            for note in view::clear(view::default_dir(), kind) {
                eprintln!("hsm-linux-probe-logs: {} view: {note}", kind.name());
            }
            return ExitCode::SUCCESS;
        }
        if args.explain {
            // Before anything the service sets up (the metrics socket, the shared folder): this
            // mode only reads. `--vector` is accepted for the service's command line; nothing
            // runs Vector here.
            let mut owners = vec![0];
            owners.extend(user_of(PROBE_USER).map(|(uid, _)| uid));
            let inputs = explain::Inputs {
                policy: args.policy.clone(),
                host_configuration: args.host_configuration.clone(),
                state_dir: args.state_dir.clone(),
                owners,
                proc_root: PathBuf::from("/proc"),
                conventional_root: PathBuf::from(CONVENTIONAL_ROOT),
            };
            print!("{}", explain::explain(&inputs, SystemTime::now()));
            return ExitCode::SUCCESS;
        }
        let (Some(vector_user), Some(validate_user)) =
            (user_of(VECTOR_USER), user_of(VALIDATE_USER))
        else {
            eprintln!(
                "hsm-linux-probe-logs: user {VECTOR_USER} or {VALIDATE_USER} does not exist (the package creates them)"
            );
            return ExitCode::from(2);
        };
        if validate_user.0 == vector_user.0 {
            eprintln!("hsm-linux-probe-logs: {VALIDATE_USER} must not have {VECTOR_USER}'s uid");
            return ExitCode::from(2);
        }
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
        // Vector's metrics come over a socket in the folder shared with Vector (root:hsm-vector
        // 0750), from Vector's user only: no port anyone could take first.
        let metrics_socket = layout.metrics_socket();
        let metrics = match layout.prepare_shared() {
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
                // Its own uid, Vector's group (the staged files are root:hsm-vector 0640).
                run_as: Some((validate_user.0, vector_user.1)),
                timeout: VectorValidate::DEFAULT_TIMEOUT,
            },
            service: Systemd::default(),
            metrics,
            layout,
            timeouts: Timeouts::default(),
            containers: Default::default(),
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
        // The journal is loaded now; every pass sets the policy it read before deleting, and the
        // first pass with a good one puts back what the journal names.
        let deleter = Deleter::new(Policy::default(), CONVENTIONAL_ROOT, "/proc", &journal);
        match (deleter.journal_problem(), deleter.hidden_files()) {
            (Some(problem), _) => {
                eprintln!("hsm-linux-probe-logs: {problem}; nothing is deleted until it can be read")
            }
            (None, 0) => {}
            (None, hidden) => eprintln!(
                "hsm-linux-probe-logs: {} names {hidden} file(s) a delete hid; the first pass with a good policy puts them back",
                journal.display()
            ),
        }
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
        let mut last_problems: Vec<String> = Vec::new();
        loop {
            let wall_ms = SystemTime::now()
                .duration_since(UNIX_EPOCH)
                .map(|d| i64::try_from(d.as_millis()).unwrap_or(i64::MAX))
                .unwrap_or(0);
            let mut status = Status::new(monotonic_ns(), wall_ms);
            helper.pass(SystemTime::now(), Instant::now(), &mut status, None);
            for note in helper.take_notes() {
                eprintln!("hsm-linux-probe-logs: {note}");
            }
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
                // A container that came, went or was made again does not wait for the next pass.
                if helper.containers.changed() {
                    break;
                }
                helper.unpack_rotated();
                std::thread::sleep(TICK);
            }
        }
    }

    #[cfg(test)]
    mod tests {
        use super::*;

        fn parse(args: &[&str]) -> Result<Args, String> {
            parse_args_from(args.iter().map(|arg| arg.to_string()))
        }

        #[test]
        fn explain_takes_the_service_options_and_no_other_mode() {
            let args = parse(&[
                "--explain",
                "--policy",
                "/p",
                "--host-configuration",
                "/h",
                "--state-dir",
                "/s",
                "--vector",
                "/v",
            ])
            .unwrap();
            assert!(args.explain);
            assert_eq!(args.policy, PathBuf::from("/p"));
            assert_eq!(args.state_dir, PathBuf::from("/s"));
            for other in [
                &["--write-unit-drop-ins"][..],
                &["--prepare-view", "read"],
                &["--clear-view", "delete"],
            ] {
                for args in [
                    [&["--explain"][..], other].concat(),
                    [other, &["--explain"][..]].concat(),
                ] {
                    let error = parse(&args).err().unwrap_or_default();
                    assert!(
                        error.contains("--explain only reads and cannot be combined with")
                            && error.contains(other[0]),
                        "{args:?}: {error}"
                    );
                }
            }
            // --allow-folder takes a folder and no other mode.
            let args = parse(&["--allow-folder", "/srv/logs", "--policy", "/p"]).unwrap();
            assert_eq!(args.allow_folder.as_deref(), Some("/srv/logs"));
            assert!(parse(&["--allow-folder"]).is_err());
            for other in [
                &["--write-unit-drop-ins"][..],
                &["--prepare-view", "read"],
                &["--clear-view", "delete"],
            ] {
                let error = parse(&[&["--allow-folder", "/srv/logs"][..], other].concat())
                    .err()
                    .unwrap_or_default();
                assert!(
                    error.contains("--allow-folder cannot be combined with"),
                    "{error}"
                );
            }
            // --add-product-key takes no value (the key comes on stdin) and no other mode.
            assert!(parse(&["--add-product-key"]).unwrap().add_product_key);
            for other in [
                &["--write-unit-drop-ins"][..],
                &["--prepare-view", "read"],
                &["--clear-view", "delete"],
                &["--allow-folder", "/srv/logs"],
            ] {
                let error = parse(&[&["--add-product-key"][..], other].concat())
                    .err()
                    .unwrap_or_default();
                assert!(
                    error.contains("--add-product-key cannot be combined with"),
                    "{error}"
                );
            }
            // The other modes alone parse as before.
            assert!(parse(&["--clear-view", "read"])
                .unwrap()
                .clear_view
                .is_some());
            assert!(
                parse(&["--write-unit-drop-ins"])
                    .unwrap()
                    .write_unit_drop_ins
            );
        }

        /// The keys file is replaced 0400 whatever mode the one before had, and never through a
        /// link: a link in its place is refused and what it points at is left alone.
        #[test]
        fn the_keys_file_is_written_0400_and_never_through_a_link() {
            use std::os::unix::fs::PermissionsExt;
            // SAFETY: geteuid has no preconditions.
            let me = unsafe { libc::geteuid() };
            let dir = std::env::temp_dir().join(format!("hsm-logs-keys-{}", std::process::id()));
            let _ = std::fs::remove_dir_all(&dir);
            std::fs::create_dir_all(&dir).unwrap();
            let store = dir.join("store");
            let file = store.join("product-keys");
            write_keys_file(&store, "product-keys", "a\n", me).unwrap();
            assert_eq!(
                std::fs::metadata(&store).unwrap().permissions().mode() & 0o077,
                0,
                "a store that is not there is made for nobody but its owner"
            );
            std::fs::set_permissions(&file, std::fs::Permissions::from_mode(0o644)).unwrap();
            write_keys_file(&store, "product-keys", "a\nb\n", me).unwrap();
            let meta = std::fs::metadata(&file).unwrap();
            assert_eq!(meta.permissions().mode() & 0o7777, 0o400);
            assert_eq!(std::fs::read_to_string(&file).unwrap(), "a\nb\n");
            std::os::unix::fs::symlink(&file, store.join("linked")).unwrap();
            let error = write_keys_file(&store, "linked", "c\n", me).unwrap_err();
            assert!(error.to_string().contains("not a regular file"), "{error}");
            assert_eq!(std::fs::read_to_string(&file).unwrap(), "a\nb\n");
            assert!(!store.join("linked.add-product-key.tmp").exists());
            assert!(write_keys_file(&store, "../escaped", "c\n", me).is_err());
            assert!(!dir.join("escaped").exists());
            let _ = std::fs::remove_dir_all(&dir);
        }

        /// The probe's unit loads the keys by their name in systemd's credential store, never by
        /// a path: for that form a missing file is not fatal, so removing the file never stops
        /// the probe from starting (a missing absolute path would).
        #[test]
        fn the_unit_loads_the_keys_by_store_name_so_a_missing_file_is_not_fatal() {
            let unit = include_str!("../../packaging/hsm-linux-probe.service");
            let wanted = format!(
                "\nLoadCredential={}:{}\n",
                product_keys::CREDENTIAL,
                product_keys::LINUX_STORE_NAME
            );
            assert!(unit.contains(&wanted), "{wanted}");
            let lines: Vec<&str> = unit
                .lines()
                .filter(|line| line.starts_with("LoadCredential=product-keys"))
                .collect();
            assert_eq!(lines.len(), 1, "{lines:?}");
            assert!(!lines[0].contains(":/"), "no absolute path: {}", lines[0]);
            assert_eq!(
                std::path::Path::new(product_keys::LINUX_STORE)
                    .join(product_keys::LINUX_STORE_NAME),
                std::path::Path::new(product_keys::LINUX_FILE)
            );
        }

        /// A store that is there is left as it is when root's and written by nobody else (`0700`,
        /// `0750`); one owned by another user, or that its group or others may write, is refused
        /// and nothing is written into it; a link in its place is refused.
        #[test]
        fn the_store_is_kept_only_when_roots_and_written_by_nobody_else() {
            use std::os::unix::fs::PermissionsExt;
            // SAFETY: geteuid has no preconditions.
            let me = unsafe { libc::geteuid() };
            let dir = std::env::temp_dir().join(format!("hsm-logs-store-{}", std::process::id()));
            let _ = std::fs::remove_dir_all(&dir);
            std::fs::create_dir_all(&dir).unwrap();
            let store = dir.join("credstore");
            let mode = |path: &std::path::Path| {
                std::fs::metadata(path).unwrap().permissions().mode() & 0o7777
            };
            open_store(&store, me).unwrap();
            assert_eq!(mode(&store) & 0o077, 0, "made for nobody but root");
            std::fs::set_permissions(&store, std::fs::Permissions::from_mode(0o750)).unwrap();
            open_store(&store, me).unwrap();
            assert_eq!(mode(&store), 0o750, "a root 0750 store is left as it is");
            for writable in [0o770, 0o757, 0o777] {
                std::fs::set_permissions(&store, std::fs::Permissions::from_mode(writable))
                    .unwrap();
                let error = write_keys_file(&store, "keys", "a\n", me).unwrap_err();
                assert!(error.to_string().contains("may write it"), "{error}");
                assert!(!store.join("keys").exists());
                assert_eq!(mode(&store), writable, "a refused store is not changed");
            }
            std::fs::set_permissions(&store, std::fs::Permissions::from_mode(0o700)).unwrap();
            // Not the owner asked for (root in the tool, this test's user here): refused.
            let error = open_store(&store, me.wrapping_add(1)).unwrap_err();
            assert!(error.to_string().contains("not to root"), "{error}");
            if me == 0 {
                // As root (the Docker run): a store really handed to another user is refused.
                let path = CString::new(store.to_str().unwrap()).unwrap();
                // SAFETY: a NUL-terminated path.
                assert_eq!(unsafe { libc::chown(path.as_ptr(), 1000, 1000) }, 0);
                let error = write_keys_file(&store, "keys", "a\n", 0).unwrap_err();
                assert!(error.to_string().contains("uid 1000"), "{error}");
                assert!(!store.join("keys").exists());
            }
            let link = dir.join("linked");
            std::os::unix::fs::symlink(&store, &link).unwrap();
            let error = open_store(&link, me).unwrap_err();
            assert!(error.to_string().contains("not a folder"), "{error}");
            let _ = std::fs::remove_dir_all(&dir);
        }

        #[test]
        fn a_store_problem_names_the_owner_or_the_mode_and_root_0700_or_0750_passes() {
            assert_eq!(store_problem(0, 0o40700, 0), None);
            assert_eq!(store_problem(0, 0o40750, 0), None);
            assert!(store_problem(1000, 0o40700, 0)
                .unwrap()
                .contains("uid 1000"));
            assert!(store_problem(0, 0o40770, 0).unwrap().contains("770"));
            assert!(store_problem(0, 0o40702, 0)
                .unwrap()
                .contains("may write it"));
        }

        /// Every text that held a key is overwritten, whatever the outcome; no message holds one.
        #[test]
        fn the_keys_read_and_given_are_wiped_on_every_way_out() {
            const A: &str = "0f8fad5b-d9cb-469f-a165-70867728950e";
            const B: &str = "7c9e6679-7425-40de-944b-e07fc1f90ae7";
            const OWN: &str = "1b4e28ba-2fa1-11d2-883f-0016d3cca427";
            let dir = std::env::temp_dir().join(format!("hsm-logs-wipe-{}", std::process::id()));
            let _ = std::fs::remove_dir_all(&dir);
            std::fs::create_dir_all(&dir).unwrap();
            let file = dir.join("keys");

            let run = |key: &str| {
                let (mut key, mut own) = (key.to_string(), OWN.to_string());
                let outcome = keys_file_with(&file, &mut key, &mut own);
                assert!(
                    key.is_empty() && own.is_empty(),
                    "the key and the own key are wiped"
                );
                outcome
            };

            // No file: added on line 1.
            let (text, line) = run(B).unwrap();
            assert_eq!((text.as_deref(), line), (Some(&*format!("{B}\n")), 1));
            std::fs::write(&file, format!("{A}\n")).unwrap();
            assert_eq!(run(A).unwrap(), (None, 1), "there already");
            for refused in [OWN, "not a key"] {
                let error = run(refused).unwrap_err();
                assert!(
                    !error.contains(&A[..8]) && !error.contains(&OWN[..8]),
                    "{error}"
                );
            }
            std::fs::write(&file, b"\xff\xfe not text").unwrap();
            let error = run(B).unwrap_err();
            assert!(error.contains("not UTF-8"), "{error}");
            let _ = std::fs::remove_dir_all(&dir);
        }

        #[test]
        fn the_replaced_policy_keeps_its_mode_and_owner() {
            use std::os::unix::fs::{MetadataExt, PermissionsExt};
            let dir =
                std::env::temp_dir().join(format!("hsm-logs-allow-mode-{}", std::process::id()));
            let _ = std::fs::remove_dir_all(&dir);
            std::fs::create_dir_all(&dir).unwrap();
            let policy = dir.join("logs-policy.json");
            std::fs::write(&policy, "{}\n").unwrap();
            std::fs::set_permissions(&policy, std::fs::Permissions::from_mode(0o600)).unwrap();
            let before = std::fs::metadata(&policy).unwrap();

            write_policy(&policy, "{\"readRoots\": [\"/srv/logs\"]}\n").unwrap();
            let after = std::fs::metadata(&policy).unwrap();
            assert_eq!(after.mode() & 0o7777, 0o600);
            assert_eq!((after.uid(), after.gid()), (before.uid(), before.gid()));
            assert_ne!(
                after.ino(),
                before.ino(),
                "replaced, not rewritten in place"
            );
            assert_eq!(
                std::fs::read_to_string(&policy).unwrap(),
                "{\"readRoots\": [\"/srv/logs\"]}\n"
            );

            std::fs::set_permissions(&policy, std::fs::Permissions::from_mode(0o640)).unwrap();
            write_policy(&policy, "{}\n").unwrap();
            assert_eq!(std::fs::metadata(&policy).unwrap().mode() & 0o7777, 0o640);

            let fresh = dir.join("new-policy.json");
            write_policy(&fresh, "{}\n").unwrap();
            assert_eq!(std::fs::metadata(&fresh).unwrap().mode() & 0o7777, 0o644);

            let link = dir.join("linked-policy.json");
            std::os::unix::fs::symlink(&policy, &link).unwrap();
            assert!(write_policy(&link, "{\"x\": 1}\n").is_err());
            assert_eq!(std::fs::read_to_string(&policy).unwrap(), "{}\n");
            assert!(std::fs::symlink_metadata(&link)
                .unwrap()
                .file_type()
                .is_symlink());
            assert!(!dir.join("linked-policy.json.allow-folder.tmp").exists());
            let _ = std::fs::remove_dir_all(&dir);
        }
    }
}
