//! The C ABI of product logs on Windows (#2040, part W2): what `hsm-agent.exe` links to run
//! [`hsm_linux_probe_logs::win`]. The header is `include/hsm_agent_logs.h`; it says what each
//! function does.
//!
//! Every entry point catches a panic (rule 6: nothing in the library may take the agent's process
//! down) and turns it into an error the agent can report. The crate is empty on other systems.

#[cfg(windows)]
mod windows;
#[cfg(windows)]
pub use windows::*;
