//! `hsm-vector.service`, through systemd.
//!
//! The helper runs as root, so it asks systemd itself (`systemctl`, which talks to PID 1 over its
//! private socket); the probe, unprivileged, never touches the unit. Vector runs while the applied
//! configuration has at least one source: enabled and started then, stopped and disabled when
//! the server takes the last source away. Its data directory is never touched.

use std::process::{Command, Stdio};

/// The unit the package installs (disabled).
pub const UNIT: &str = "hsm-vector.service";

/// What the helper does with the Vector service.
pub trait VectorService {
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

/// The real one.
pub struct Systemd {
    pub unit: String,
}

impl Default for Systemd {
    fn default() -> Self {
        Self {
            unit: UNIT.to_string(),
        }
    }
}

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

    /// Vector's main process (`MainPID`), the owner its metrics listener must have.
    pub fn main_pid(&self) -> Result<u32, String> {
        let output = self.systemctl(&["show", "--property=MainPID", "--value"])?;
        let text = String::from_utf8_lossy(&output.stdout);
        match text.trim().parse::<u32>() {
            Ok(0) => Err(format!("{} has no main process", self.unit)),
            Ok(pid) if output.status.success() => Ok(pid),
            _ => Err(format!("systemctl show {}: {}", self.unit, output.status)),
        }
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

impl VectorService for Systemd {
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
