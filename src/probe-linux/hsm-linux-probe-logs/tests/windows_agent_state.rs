//! The Windows layer over the folders the agent secured (#2040, part W2 step 4): the state
//! directory, `HSM\logs` and `HSM\logs-policy.json` as `hsm-agent --install` leaves them, made by
//! the agent's own code (`hsm_agent_vector_smoke_tool`) under a scratch `%ProgramData%`.
//!
//! * `vector validate`, in its restricted low-integrity child, still reads the configuration and
//!   the logins (`shared\secrets.json`) under the agent's ACLs; with a label that forbids a low
//!   reader (the fail-first) it no longer can;
//! * the policy file the agent writes is the Windows defaults, and its descriptor passes the
//!   layer's own check (`policy_file.rs`); `read_policy` takes the file itself only when the
//!   Administrators own it (an elevated run).
//!
//! `#[ignore]`d: `src/agent/tests/product_logs_smoke.ps1` prepares the folders and runs them with
//! `HSM_SMOKE_PROGRAM_DATA` (the scratch `%ProgramData%`), `HSM_VECTOR_BIN`,
//! `HSM_SMOKE_POLICY_SDDL` (the agent's policy descriptor) and, elevated, `HSM_SMOKE_ELEVATED=1`.

#![cfg(all(windows, feature = "helper"))]

use std::collections::BTreeSet;
use std::path::PathBuf;

use hsm_linux_probe_logs::apply::{Applier, StateFs, Timeouts, Validator};
use hsm_linux_probe_logs::host_config::HostConfiguration;
use hsm_linux_probe_logs::metrics::{MetricsSource, VectorMetrics};
use hsm_linux_probe_logs::platform::Platform;
use hsm_linux_probe_logs::policy::Policy;
use hsm_linux_probe_logs::schema;
use hsm_linux_probe_logs::service::VectorService;
use hsm_linux_probe_logs::win::policy_file::{check_descriptor, read_policy};
use hsm_linux_probe_logs::win::validate::WinValidate;
use hsm_linux_probe_logs::win::writes::WinState;
use windows_sys::Win32::Foundation::LocalFree;
use windows_sys::Win32::Security::Authorization::{
    ConvertStringSecurityDescriptorToSecurityDescriptorW, SetNamedSecurityInfoW, SDDL_REVISION_1,
    SE_FILE_OBJECT,
};
use windows_sys::Win32::Security::{
    GetSecurityDescriptorSacl, ACL, LABEL_SECURITY_INFORMATION, PSECURITY_DESCRIPTOR,
};

const IGNORED: &str = "run by src/agent/tests/product_logs_smoke.ps1";

struct Service(bool);

impl VectorService for Service {
    fn is_active(&mut self) -> Result<bool, String> {
        Ok(self.0)
    }
    fn enable_and_start(&mut self) -> Result<(), String> {
        self.0 = true;
        Ok(())
    }
    fn disable_and_stop(&mut self) -> Result<(), String> {
        self.0 = false;
        Ok(())
    }
    fn restart(&mut self) -> Result<(), String> {
        Ok(())
    }
    fn reload(&mut self) -> Result<(), String> {
        Ok(())
    }
}

struct Metrics;

impl MetricsSource for Metrics {
    fn scrape(&self) -> Result<VectorMetrics, String> {
        Ok(VectorMetrics::default())
    }
}

fn env(name: &str) -> String {
    std::env::var(name).unwrap_or_else(|_| panic!("{name} must be set ({IGNORED})"))
}

fn program_data() -> String {
    env("HSM_SMOKE_PROGRAM_DATA")
}

fn platform() -> Platform {
    Platform::windows(&program_data()).unwrap()
}

/// A self-relative security descriptor from SDDL, freed on drop.
struct Descriptor(PSECURITY_DESCRIPTOR);

impl Descriptor {
    fn parse(sddl: &str) -> Descriptor {
        let wide: Vec<u16> = sddl.encode_utf16().chain(std::iter::once(0)).collect();
        let mut descriptor: PSECURITY_DESCRIPTOR = std::ptr::null_mut();
        // SAFETY: a NUL-terminated string; the descriptor is freed in drop.
        let ok = unsafe {
            ConvertStringSecurityDescriptorToSecurityDescriptorW(
                wide.as_ptr(),
                SDDL_REVISION_1,
                &mut descriptor,
                std::ptr::null_mut(),
            )
        };
        assert!(ok != 0, "{sddl} does not parse");
        Descriptor(descriptor)
    }
}

impl Drop for Descriptor {
    fn drop(&mut self) {
        // SAFETY: allocated by ConvertStringSecurityDescriptorToSecurityDescriptorW.
        unsafe { LocalFree(self.0) };
    }
}

/// Set `path`'s mandatory label from the SACL of `sddl` (e.g. `S:(ML;;NRNW;;;ME)`).
fn set_label(path: &std::path::Path, sddl: &str) {
    let descriptor = Descriptor::parse(sddl);
    let mut present = 0;
    let mut defaulted = 0;
    let mut sacl: *mut ACL = std::ptr::null_mut();
    // SAFETY: a valid descriptor; the SACL points into it, which outlives the call below.
    assert!(
        unsafe { GetSecurityDescriptorSacl(descriptor.0, &mut present, &mut sacl, &mut defaulted) }
            != 0
    );
    let wide: Vec<u16> = path
        .as_os_str()
        .to_string_lossy()
        .encode_utf16()
        .chain(std::iter::once(0))
        .collect();
    // SAFETY: a NUL-terminated path and a SACL from a live descriptor.
    let status = unsafe {
        SetNamedSecurityInfoW(
            wide.as_ptr(),
            SE_FILE_OBJECT,
            LABEL_SECURITY_INFORMATION,
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            std::ptr::null(),
            sacl,
        )
    };
    assert_eq!(status, 0, "cannot label {}", path.display());
}

#[test]
#[ignore = "run by src/agent/tests/product_logs_smoke.ps1"]
fn restricted_validate_reads_the_configuration_and_logins_under_the_agents_acls() {
    let golden = PathBuf::from(env!("CARGO_MANIFEST_DIR"))
        .join("../../../tests/contracts/product-logs/host-configuration.windows.json");
    let configuration =
        HostConfiguration::parse(&std::fs::read_to_string(&golden).unwrap()).unwrap();
    let platform = platform();

    // A policy that allows what the golden reads (as in tests/windows_vector.rs).
    let mut read_roots = BTreeSet::from([platform.conventional_root.display().to_string()]);
    let mut channels = BTreeSet::new();
    for file in &configuration.files {
        for source in file.spec["sources"]
            .as_object()
            .into_iter()
            .flatten()
            .map(|(_, s)| s)
        {
            if let Some(root) = source["root"].as_str() {
                if root != schema::CONVENTION_ROOT {
                    read_roots.insert(root.to_string());
                }
            }
            for channel in source["channels"].as_array().into_iter().flatten() {
                channels.insert(channel.as_str().unwrap().to_string());
            }
        }
    }
    let policy = Policy::parse_for(
        &serde_json::json!({
            "sinkHosts": ["logs.example.com"],
            "readRoots": read_roots,
            "eventLogChannels": channels,
        })
        .to_string(),
        platform,
    )
    .unwrap();

    let state = WinState {
        state_dir: PathBuf::from(program_data()).join(r"HSM\vector"),
    };
    let vector = PathBuf::from(env("HSM_VECTOR_BIN"));
    let mut applier = Applier {
        layout: state.clone(),
        validator: WinValidate::new(vector.clone()),
        service: Service(false),
        metrics: Metrics,
        timeouts: Timeouts::default(),
        containers: Default::default(),
    };
    let report = applier.apply(&configuration, &policy);
    assert!(report.complete(), "{report:#?}");

    // What Vector will run: the configuration in config\, its logins in shared\secrets.json.
    let mut files: Vec<PathBuf> = std::fs::read_dir(state.config_dir())
        .unwrap()
        .map(|entry| entry.unwrap().path())
        .filter(|path| path.extension().is_some_and(|ext| ext == "json"))
        .collect();
    files.sort();
    assert!(!files.is_empty());
    let secrets = state.state_dir.join(r"shared\secrets.json");
    assert!(secrets.is_file(), "{}", secrets.display());
    WinValidate::new(vector.clone())
        .validate(&files, &[])
        .expect("the restricted validate reads config\\ and shared\\secrets.json");

    // Fail-first: a label that keeps a low-integrity reader out of the logins, and the same
    // validate can no longer resolve them. So the read above went through the ACLs and labels
    // the agent left, and nothing else is needed for the child.
    set_label(&secrets, "S:(ML;;NRNW;;;ME)");
    let refused = WinValidate::new(vector).validate(&files, &[]);
    set_label(&secrets, "S:(ML;;NW;;;ME)");
    let error = refused.expect_err("a low-integrity child reads a file labelled no-read-up");
    eprintln!("refused as expected: {error}");
}

#[test]
#[ignore = "run by src/agent/tests/product_logs_smoke.ps1"]
fn the_agents_policy_file_is_the_windows_defaults() {
    let platform = platform();
    let path = PathBuf::from(program_data()).join(r"HSM\logs-policy.json");
    let text = std::fs::read_to_string(&path).unwrap();
    assert_eq!(
        Policy::parse_for(&text, platform.clone()).unwrap(),
        Policy::defaults_for(platform.clone())
    );
    let read = read_policy(&path, platform.clone());
    if std::env::var("HSM_SMOKE_ELEVATED").as_deref() == Ok("1") {
        assert_eq!(read.unwrap(), Policy::defaults_for(platform));
    } else {
        // Unelevated the smoke's own account owns it, and the layer refuses that.
        let error = read.expect_err("a policy file this account owns is refused");
        assert!(
            error.contains("not owned by SYSTEM or the Administrators group"),
            "{error}"
        );
    }
}

#[test]
#[ignore = "run by src/agent/tests/product_logs_smoke.ps1"]
fn the_agents_policy_descriptor_passes_the_layers_check() {
    let sddl = env("HSM_SMOKE_POLICY_SDDL");
    let descriptor = Descriptor::parse(&sddl);
    // SAFETY: a valid descriptor with an owner and a DACL.
    unsafe { check_descriptor(descriptor.0) }.unwrap_or_else(|error| panic!("{sddl}: {error}"));

    // Fail-first: the same with write for Authenticated Users is refused.
    let loose = Descriptor::parse(&format!("{sddl}(A;;FW;;;AU)"));
    // SAFETY: as above.
    let error = unsafe { check_descriptor(loose.0) }.expect_err("write for AU is refused");
    assert!(error.contains("someone other than SYSTEM"), "{error}");
}
