//! The Linux part of applying (#2040, part W2 step 2): where the helper keeps Vector's state, how
//! it writes there (root's files, Vector's group reading them, modes from the first byte) and the
//! bundled Vector's `validate` as its own user. The algorithm is the portable `Applier`.

use std::fs;
use std::io::Read;
use std::os::unix::fs::PermissionsExt;
use std::os::unix::process::CommandExt;
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use std::thread;
use std::time::{Duration, Instant};

use serde_json::json;

use super::{base_file_with, io_error, summary, StateFs, Validator};
use crate::host_config::Secrets;
use crate::secrets;

/// Where everything is.
#[derive(Clone, Debug)]
pub struct Layout {
    /// `/var/lib/hsm-vector` (`data/` is the Vector unit's `StateDirectory=`).
    pub state_dir: PathBuf,
    /// The Vector binary, for `vector validate`.
    pub vector_bin: PathBuf,
    /// Vector's own user (uid, gid), when it is not the helper's: the folders and files the
    /// helper writes are then root's with Vector's group reading them, and the data directory is
    /// Vector's. `None` in the tests, where Vector runs as the test.
    pub vector_user: Option<(u32, u32)>,
}

impl Layout {
    pub fn config_dir(&self) -> PathBuf {
        StateFs::config_dir(self)
    }
    pub fn staging_dir(&self) -> PathBuf {
        StateFs::staging_dir(self)
    }
    pub fn data_dir(&self) -> PathBuf {
        StateFs::data_dir(self)
    }
    /// What Vector's unit sees of the helper's state besides its configuration: the logins and
    /// the metrics socket. The rest of the state folder (staging, `applied.json`, the deletion
    /// journal) is not in its view.
    pub fn shared_dir(&self) -> PathBuf {
        StateFs::shared_dir(self)
    }
    pub fn secrets_file(&self) -> PathBuf {
        StateFs::secrets_file(self)
    }
    /// What was applied, with the version of each file.
    pub fn applied_file(&self) -> PathBuf {
        StateFs::applied_file(self)
    }
    /// The helper listens here; Vector sends its metrics to it (`crate::metrics`).
    pub fn metrics_socket(&self) -> PathBuf {
        self.shared_dir().join("metrics.sock")
    }
    /// The state folder and the folder shared with Vector, root's with Vector's group reading
    /// them: before the helper listens on the metrics socket.
    pub fn prepare_shared(&self) -> Result<(), String> {
        own_dir(&self.state_dir, self.group())?;
        own_dir(&self.shared_dir(), self.group())
    }
    fn group(&self) -> Option<u32> {
        self.vector_user.map(|(_, gid)| gid)
    }
}

impl StateFs for Layout {
    fn state_dir(&self) -> &Path {
        &self.state_dir
    }

    fn base_file(&self, secrets_file: &Path) -> String {
        base_file(self, secrets_file)
    }

    fn own_dir(&self, path: &Path) -> Result<(), String> {
        own_dir(path, self.group())
    }

    fn prepare_data_dir(&self, path: &Path) -> Result<(), String> {
        data_dir(path, self.vector_user)
    }

    /// Created like the helper's other folders (root's, 0750 with Vector's group reading it, so
    /// `hsm-vector-validate` reads it too) when missing; postinst makes it so. Never changed once
    /// there: its owner and mode are the host administrator's.
    fn prepare_local_dir(&self, path: &Path) -> Result<(), String> {
        if fs::symlink_metadata(path).is_ok() {
            return Ok(());
        }
        own_dir(path, self.group())
    }

    fn write_shared(&self, path: &Path, bytes: &[u8]) -> std::io::Result<()> {
        secrets::write_for(path, bytes, self.group())
    }

    fn write_secrets(&self, path: &Path, secrets: &Secrets) -> std::io::Result<()> {
        secrets::write(path, secrets, self.group())
    }

    fn write_private(&self, path: &Path, bytes: &[u8]) -> std::io::Result<()> {
        secrets::write_private(path, bytes)
    }

    /// `rename(2)`: the file keeps its owner, group and mode.
    fn move_into(&self, from: &Path, to: &Path) -> std::io::Result<()> {
        fs::rename(from, to)
    }

    fn sync_dir(&self, dir: &Path) -> std::io::Result<()> {
        fs::File::open(dir)?.sync_all()
    }
}

/// The base file. `secrets_file` differs between the live copy and the staging copy, so the
/// staging check resolves the logins being applied. Vector's internal metrics go to the helper's
/// unix socket.
pub fn base_file(layout: &Layout, secrets_file: &Path) -> String {
    base_file_with(
        &layout.data_dir(),
        secrets_file,
        // To the helper's socket: no TCP port another user could take first. Dropped, not
        // queued, while the helper does not listen.
        json!({
            "type": "socket",
            "inputs": [crate::metrics::METRIC_FILTER_ID],
            "mode": "unix",
            "path": layout.metrics_socket(),
            "encoding": {"codec": "json"},
            "framing": {"method": "newline_delimited"},
            "healthcheck": {"enabled": false},
            "buffer": {"type": "memory", "max_events": 1000, "when_full": "drop_newest"}
        }),
    )
}

/// A folder only its owner (root) writes: 0700, or 0750 with Vector's group reading it.
/// Created when missing, and its group and mode set only when they differ: a `chown` or `chmod`
/// of `config` is a change Vector's folder watch reloads on, even when it changes nothing, and a
/// pass that changes nothing must not make Vector reload (with a broken `local` file it refused,
/// and a later apply took that refusal for its own, CI run 48289393927).
fn own_dir(path: &Path, group: Option<u32>) -> Result<(), String> {
    use std::os::unix::fs::MetadataExt;
    fs::create_dir_all(path).map_err(|error| io_error("create", path, error))?;
    let meta = fs::metadata(path).map_err(|error| io_error("stat", path, error))?;
    if let Some(group) = group {
        if meta.gid() != group {
            std::os::unix::fs::chown(path, None, Some(group))
                .map_err(|error| io_error("chown", path, error))?;
        }
    }
    let mode = if group.is_some() { 0o750 } else { 0o700 };
    if meta.mode() & 0o7777 != mode {
        fs::set_permissions(path, fs::Permissions::from_mode(mode))
            .map_err(|error| io_error("chmod", path, error))?;
    }
    Ok(())
}

/// Vector's data directory: Vector's own (its unit's `StateDirectory=` makes it so); created here
/// only when missing, and never changed once there.
fn data_dir(path: &Path, user: Option<(u32, u32)>) -> Result<(), String> {
    let Some((uid, gid)) = user else {
        return own_dir(path, None);
    };
    if fs::symlink_metadata(path).is_ok() {
        return Ok(());
    }
    fs::create_dir(path).map_err(|error| io_error("create", path, error))?;
    std::os::unix::fs::chown(path, Some(uid), Some(gid))
        .map_err(|error| io_error("chown", path, error))?;
    fs::set_permissions(path, fs::Permissions::from_mode(0o700))
        .map_err(|error| io_error("chmod", path, error))
}

/// The bundled Vector's `validate`, with an empty environment (nothing in the helper's
/// environment, `VECTOR_*`, changes what it checks), as the given user (`hsm-vector-validate`,
/// a uid of its own so the running Vector cannot reach it through `/proc/<pid>/root`), and
/// killed with its process group when it does not finish within `timeout`.
pub struct VectorValidate {
    pub binary: PathBuf,
    /// (uid, gid) to run it as.
    pub run_as: Option<(u32, u32)>,
    pub timeout: Duration,
}

impl VectorValidate {
    pub const DEFAULT_TIMEOUT: Duration = Duration::from_secs(60);
}

/// Read a pipe to its end on a thread, keeping the first `limit` bytes (the rest is read and
/// dropped, so the child never blocks on a full pipe).
fn drain<R: Read + Send + 'static>(pipe: Option<R>, limit: u64) -> thread::JoinHandle<Vec<u8>> {
    thread::spawn(move || {
        let mut kept = Vec::new();
        if let Some(mut pipe) = pipe {
            let _ = (&mut pipe).take(limit).read_to_end(&mut kept);
            let _ = std::io::copy(&mut pipe, &mut std::io::sink());
        }
        kept
    })
}

impl Validator for VectorValidate {
    fn validate(&mut self, files: &[PathBuf], dirs: &[PathBuf]) -> Result<(), String> {
        let mut command = Command::new(&self.binary);
        command
            .args(["validate", "--no-environment", "--resolve-secrets"])
            .env_clear()
            .env("PATH", "/usr/sbin:/usr/bin:/sbin:/bin")
            .stdin(Stdio::null())
            .stdout(Stdio::piped())
            .stderr(Stdio::piped())
            // Its own process group, so a kill takes anything it started too.
            .process_group(0);
        if let Some((uid, gid)) = self.run_as {
            // std drops the supplementary groups (setgroups(0)) before it changes the ids.
            command.uid(uid).gid(gid);
        }
        for file in files {
            command.arg("--config-json").arg(file);
        }
        for dir in dirs {
            command.arg("--config-dir").arg(dir);
        }
        let mut child = command
            .spawn()
            .map_err(|error| format!("cannot run {}: {error}", self.binary.display()))?;
        let stdout = drain(child.stdout.take(), 1 << 20);
        let stderr = drain(child.stderr.take(), 1 << 20);
        let deadline = Instant::now() + self.timeout;
        let kill = |child: &mut std::process::Child| {
            if let Ok(pid) = libc::pid_t::try_from(child.id()) {
                // SAFETY: kill(2) on the process group of our own child.
                unsafe { libc::kill(-pid, libc::SIGKILL) };
            }
            let _ = child.kill();
            let _ = child.wait();
        };
        let status = loop {
            match child.try_wait() {
                Ok(Some(status)) => break Some(status),
                Ok(None) if Instant::now() >= deadline => {
                    kill(&mut child);
                    break None;
                }
                Ok(None) => thread::sleep(Duration::from_millis(20)),
                Err(error) => {
                    kill(&mut child);
                    return Err(format!("cannot wait for vector validate: {error}"));
                }
            }
        };
        let mut text = String::from_utf8_lossy(&stdout.join().unwrap_or_default()).into_owned();
        text.push('\n');
        text.push_str(&String::from_utf8_lossy(&stderr.join().unwrap_or_default()));
        match status {
            None => Err(format!(
                "vector validate did not finish within {} s and was killed",
                self.timeout.as_secs()
            )),
            Some(status) if status.success() => Ok(()),
            Some(status) => Err(summary(&text, status.code())),
        }
    }
}
