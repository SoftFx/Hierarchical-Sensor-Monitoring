//! The Windows layer of product logs (#2040, part W2 step 3): what the Windows agent
//! (`hsm-agent.exe`, linked with this crate through `hsm-agent-logs-ffi`) does on the host where
//! the Linux helper uses Linux. The algorithm is the portable one (`crate::apply::Applier`,
//! `crate::files::Survey`, `crate::rule`, `crate::report`); this is how it reaches Windows:
//!
//! * [`handles`] — relative opens that follow no reparse point, final paths, file facts;
//! * [`files`] — one matched name of the survey: identity from `FILE_ID_INFO`, a link turns
//!   deletion off for its source;
//! * [`deletion`] — one handle with `DELETE` and a share mode of read and delete, the checks
//!   through it, POSIX delete;
//! * [`writes`] — atomic writes (temp file in the target folder, `FlushFileBuffers`,
//!   `MoveFileExW`) and the Windows `StateFs`;
//! * [`validate`] — `vector validate` with a restricted token at low integrity, in a job object;
//! * [`service`] — `HsmVector` through the agent's SCM code (C callbacks);
//! * [`policy_file`] — the host's policy file, read only when only SYSTEM and the administrators
//!   could have written it;
//! * [`metrics`] — Vector's internal metrics through its `file` sink;
//! * [`agent`] — one pass.

pub mod agent;
pub mod deletion;
pub mod files;
pub mod handles;
pub mod metrics;
pub mod policy_file;
pub mod service;
pub mod validate;
pub mod writes;
