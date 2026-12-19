//! `hsm-vector.service`, through systemd.
//!
//! The helper runs as root, so it asks systemd itself (`systemctl`, which talks to PID 1 over its
//! private socket); the probe, unprivileged, never touches the unit. Vector runs while the applied
//! configuration has at least one source: enabled and started then, stopped and disabled when
//! the server takes the last source away. Stopping it never touches its data directory (only the
//! applier removes the read positions of a source that is gone, #2102).

use std::path::{Path, PathBuf};
#[cfg(target_os = "linux")]
use std::process::{Command, Stdio};
use std::time::{Duration, SystemTime, UNIX_EPOCH};

/// The unit the package installs (disabled).
pub const UNIT: &str = "hsm-vector.service";
/// The helper's own unit.
pub const HELPER_UNIT: &str = "hsm-linux-probe-logs.service";

/// What systemd says of a unit: whether it has read the unit's files since they changed, and
/// since when the unit runs (whole seconds).
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct UnitState {
    pub need_daemon_reload: bool,
    pub active_since: Option<SystemTime>,
}

impl UnitState {
    /// Parse `systemctl show -p NeedDaemonReload -p ActiveState -p ActiveEnterTimestamp
    /// --timestamp=unix`.
    pub fn parse(text: &str) -> UnitState {
        let mut state = UnitState {
            need_daemon_reload: false,
            active_since: None,
        };
        let mut active = false;
        let mut since = None;
        for line in text.lines() {
            match line.split_once('=') {
                Some(("NeedDaemonReload", value)) => state.need_daemon_reload = value == "yes",
                Some(("ActiveState", value)) => active = value == "active",
                Some(("ActiveEnterTimestamp", value)) => {
                    since = value
                        .strip_prefix('@')
                        .and_then(|secs| secs.parse::<u64>().ok())
                        .map(|secs| UNIX_EPOCH + Duration::from_secs(secs));
                }
                _ => {}
            }
        }
        if active {
            state.active_since = since;
        }
        state
    }

    /// Why the running unit does not have what `files` (its drop-in, the policy its view is made
    /// from) say now, if it does not: systemd has not read a changed unit file, or one of them
    /// changed after the unit started (compared in whole seconds).
    pub fn stale(&self, unit: &str, files: &[&Path]) -> Option<String> {
        if self.need_daemon_reload {
            return Some(format!(
                "systemd has not read the changed files of {unit}: run `systemctl daemon-reload` and `systemctl try-restart {unit}`"
            ));
        }
        let since = self.active_since?;
        let since = since.duration_since(UNIX_EPOCH).ok()?.as_secs();
        for file in files {
            let Ok(modified) = std::fs::metadata(file).and_then(|metadata| metadata.modified())
            else {
                continue;
            };
            let modified = modified.duration_since(UNIX_EPOCH).ok()?.as_secs();
            if modified > since {
                return Some(format!(
                    "{unit} runs with what {} said before it changed: run `systemctl try-restart {unit}`",
                    file.display()
                ));
            }
        }
        None
    }
}

/// What the helper does with the Vector service.
pub trait VectorService {
    /// What systemd says of `unit`; `None` when it cannot tell (the tests' fakes).
    fn unit_state(&mut self, unit: &str) -> Result<Option<UnitState>, String> {
        let _ = unit;
        Ok(None)
    }
    /// When the service was last asked to stop; `None`: not since the host started, or not known.
    fn last_stop(&mut self) -> Option<SystemTime> {
        None
    }
    /// The root folder the running service sees (`/proc/<pid>/root`); `None`: it does not run, or
    /// is not known.
    fn root(&mut self) -> Option<PathBuf> {
        None
    }
    fn is_active(&mut self) -> Result<bool, String>;
    /// Enable and start (`enable --now`); a running one is left running.
    fn enable_and_start(&mut self) -> Result<(), String>;
    /// Stop and disable (`disable --now`).
    fn disable_and_stop(&mut self) -> Result<(), String>;
    fn restart(&mut self) -> Result<(), String>;
    /// Ask a running Vector to read its configuration again (`SIGHUP` to its main process):
    /// a rotated login in the secrets file is not something `--watch-config` sees.
    fn reload(&mut self) -> Result<(), String>;
}

/// The real one, on Linux.
#[cfg(target_os = "linux")]
pub struct Systemd {
    pub unit: String,
}

#[cfg(target_os = "linux")]
impl Default for Systemd {
    fn default() -> Self {
        Self {
            unit: UNIT.to_string(),
        }
    }
}

#[cfg(target_os = "linux")]
impl Systemd {
    fn systemctl(&self, args: &[&str]) -> Result<std::process::Output, String> {
        Command::new("systemctl")
            .args(args)
            .arg(&self.unit)
            .env_clear()
            .env("PATH", "/usr/sbin:/usr/bin:/sbin:/bin")
            .stdin(Stdio::null())
            .output()
            .map_err(|error| format!("cannot run systemctl: {error}"))
    }

    fn run(&self, args: &[&str]) -> Result<(), String> {
        let output = self.systemctl(args)?;
        if output.status.success() {
            Ok(())
        } else {
            Err(format!(
                "systemctl {} {}: {} {}",
                args.join(" "),
                self.unit,
                output.status,
                String::from_utf8_lossy(&output.stderr).trim()
            ))
        }
    }
}

#[cfg(target_os = "linux")]
impl VectorService for Systemd {
    fn unit_state(&mut self, unit: &str) -> Result<Option<UnitState>, String> {
        let output = Command::new("systemctl")
            .args([
                "show",
                "--timestamp=unix",
                "-p",
                "NeedDaemonReload",
                "-p",
                "ActiveState",
                "-p",
                "ActiveEnterTimestamp",
                unit,
            ])
            .env_clear()
            .env("PATH", "/usr/sbin:/usr/bin:/sbin:/bin")
            .stdin(Stdio::null())
            .output()
            .map_err(|error| format!("cannot run systemctl: {error}"))?;
        if !output.status.success() {
            return Err(format!("systemctl show {unit}: {}", output.status));
        }
        Ok(Some(UnitState::parse(&String::from_utf8_lossy(
            &output.stdout,
        ))))
    }

    fn last_stop(&mut self) -> Option<SystemTime> {
        let output = self
            .systemctl(&["show", "--value", "-p", "ActiveExitTimestampMonotonic"])
            .ok()?;
        let micros: u64 = String::from_utf8_lossy(&output.stdout)
            .trim()
            .parse()
            .ok()?;
        // SAFETY: timespec is plain data that clock_gettime fills.
        let mut now: libc::timespec = unsafe { std::mem::zeroed() };
        // SAFETY: a valid clock and a timespec to write into.
        unsafe { libc::clock_gettime(libc::CLOCK_MONOTONIC, &mut now) };
        let now = Duration::new(now.tv_sec as u64, now.tv_nsec as u32);
        let ago = now.checked_sub(Duration::from_micros(micros))?;
        (micros > 0).then(|| SystemTime::now() - ago)
    }

    fn root(&mut self) -> Option<PathBuf> {
        let output = self.systemctl(&["show", "--value", "-p", "MainPID"]).ok()?;
        let pid: u32 = String::from_utf8_lossy(&output.stdout)
            .trim()
            .parse()
            .ok()?;
        (pid > 0).then(|| format!("/proc/{pid}/root").into())
    }

    fn is_active(&mut self) -> Result<bool, String> {
        // Exit 0: active; 3: inactive or failed; anything else is a question systemd did not
        // answer.
        let output = self.systemctl(&["is-active", "--quiet"])?;
        match output.status.code() {
            Some(0) => Ok(true),
            Some(3) => Ok(false),
            _ => Err(format!(
                "systemctl is-active {}: {}",
                self.unit, output.status
            )),
        }
    }

    fn enable_and_start(&mut self) -> Result<(), String> {
        self.run(&["enable", "--now", "--quiet"])
    }

    fn disable_and_stop(&mut self) -> Result<(), String> {
        self.run(&["disable", "--now", "--quiet"])
    }

    fn restart(&mut self) -> Result<(), String> {
        self.run(&["restart"])
    }

    fn reload(&mut self) -> Result<(), String> {
        // systemd sends the signal itself: the unit needs no `ExecReload=` and so no `kill`
        // binary, which a minimal Debian does not have (procps is not essential).
        self.run(&["kill", "--kill-whom=main", "--signal=SIGHUP"])
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// Third review, finding 4: a drop-in on disk is not what the unit runs with until systemd
    /// read it and the unit started again.
    #[test]
    fn a_unit_older_than_its_drop_in_or_not_reloaded_is_reported() {
        let dir = std::env::temp_dir().join(format!("hsm-unit-state-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let drop_in = dir.join("policy.conf");
        std::fs::write(&drop_in, "[Service]\n").unwrap();
        let written = std::fs::metadata(&drop_in)
            .unwrap()
            .modified()
            .unwrap()
            .duration_since(UNIX_EPOCH)
            .unwrap()
            .as_secs();
        let shown = |reload: &str, active: &str, since: u64| {
            UnitState::parse(&format!(
                "NeedDaemonReload={reload}\nActiveState={active}\nActiveEnterTimestamp=@{since}\n"
            ))
        };
        let unit = "hsm-vector.service";
        assert_eq!(
            shown("no", "active", written).stale(unit, &[&drop_in]),
            None
        );
        assert_eq!(
            shown("no", "active", written + 5).stale(unit, &[&drop_in]),
            None
        );
        let older = shown("no", "active", written - 5).stale(unit, &[&drop_in]);
        assert!(older.unwrap().contains("try-restart hsm-vector.service"));
        let unread = shown("yes", "active", written + 5).stale(unit, &[&drop_in]);
        assert!(unread.unwrap().contains("daemon-reload"));
        // Not running: nothing runs with an old view.
        assert_eq!(
            shown("no", "inactive", written - 5).stale(unit, &[&drop_in]),
            None
        );
        // A missing file says nothing.
        assert_eq!(
            shown("no", "active", written - 5).stale(unit, &[&dir.join("missing")]),
            None
        );
        let _ = std::fs::remove_dir_all(&dir);
    }
}
