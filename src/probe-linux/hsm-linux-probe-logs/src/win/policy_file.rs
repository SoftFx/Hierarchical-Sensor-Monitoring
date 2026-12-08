//! The host's policy file on Windows (`%ProgramData%\HSM\logs-policy.json`, #2040, part W2): read
//! only when nobody but the system and the administrators could have written it.
//!
//! It is opened without following a reparse point and must be a regular file with one name (a
//! hard link would let whoever owns the other name change it), owned by SYSTEM or the
//! Administrators group, with a DACL that gives write, append, delete, `WRITE_DAC` or
//! `WRITE_OWNER` (or the generic rights that hold them) to nobody else. A missing file is the
//! defaults (nothing shipped). The security descriptor and the text are read through the same
//! handle.
//!
//! The same owner and DACL rules judge the `local` Vector folder and its files ([`check_entry`],
//! #2118 part 8), with the agent's own account trusted besides (LocalSystem in production).

use std::fs::OpenOptions;
use std::io::Read;
use std::os::windows::fs::OpenOptionsExt;
use std::os::windows::io::AsRawHandle;
use std::path::Path;

use windows_sys::Win32::Foundation::{
    CloseHandle, LocalFree, GENERIC_ALL, GENERIC_READ, GENERIC_WRITE, HANDLE, LUID,
};
use windows_sys::Win32::Security::Authorization::{
    AuthzContextInfoGroupsSids, AuthzFreeContext, AuthzFreeResourceManager,
    AuthzGetInformationFromContext, AuthzInitializeContextFromSid, AuthzInitializeResourceManager,
    GetSecurityInfo, AUTHZ_CLIENT_CONTEXT_HANDLE, AUTHZ_RESOURCE_MANAGER_HANDLE,
    AUTHZ_RM_FLAG_NO_AUDIT, SE_FILE_OBJECT,
};
use windows_sys::Win32::Security::{
    EqualSid, GetAce, GetSecurityDescriptorDacl, GetSecurityDescriptorOwner, GetTokenInformation,
    IsWellKnownSid, TokenUser, WinBuiltinAdministratorsSid, WinLocalSystemSid, ACE_HEADER, ACL,
    DACL_SECURITY_INFORMATION, INHERIT_ONLY_ACE, OWNER_SECURITY_INFORMATION, PSECURITY_DESCRIPTOR,
    PSID, SID_AND_ATTRIBUTES, TOKEN_GROUPS, TOKEN_QUERY, TOKEN_USER,
};
use windows_sys::Win32::Storage::FileSystem::{
    DELETE, FILE_APPEND_DATA, FILE_FLAG_BACKUP_SEMANTICS, FILE_FLAG_OPEN_REPARSE_POINT,
    FILE_SHARE_DELETE, FILE_SHARE_READ, FILE_SHARE_WRITE, FILE_WRITE_DATA, READ_CONTROL, WRITE_DAC,
    WRITE_OWNER,
};
use windows_sys::Win32::System::SystemServices::{
    ACCESS_ALLOWED_ACE_TYPE, ACCESS_DENIED_ACE_TYPE, ACCESS_DENIED_CALLBACK_ACE_TYPE,
    ACCESS_DENIED_CALLBACK_OBJECT_ACE_TYPE, ACCESS_DENIED_OBJECT_ACE_TYPE,
};
use windows_sys::Win32::System::Threading::{GetCurrentProcess, OpenProcessToken};

use crate::platform::Platform;
use crate::policy::Policy;
use crate::win::handles::Facts;

/// The rights that change the file or who may change it.
const WRITE_RIGHTS: u32 = FILE_WRITE_DATA
    | FILE_APPEND_DATA
    | DELETE
    | WRITE_DAC
    | WRITE_OWNER
    | GENERIC_WRITE
    | GENERIC_ALL;

/// The longest policy file read.
const MAX_BYTES: u64 = 1 << 20;

/// SYSTEM or the Administrators group, or `also` (a SID, or null for nobody else).
fn trusted(sid: PSID, also: PSID) -> bool {
    // SAFETY: SIDs from a security descriptor and a token buffer that outlive the call.
    !sid.is_null()
        && unsafe {
            IsWellKnownSid(sid, WinLocalSystemSid) != 0
                || IsWellKnownSid(sid, WinBuiltinAdministratorsSid) != 0
                || (!also.is_null() && EqualSid(sid, also) != 0)
        }
}

/// Whether the account `sid` is a member of BUILTIN\Administrators, through nested groups too, as
/// Authz computes the groups of a logon of it. False for a group's SID, an unknown account or one
/// whose groups cannot be read (a domain account the domain does not answer for).
fn is_administrator(sid: PSID) -> bool {
    if sid.is_null() {
        return false;
    }
    let mut manager: AUTHZ_RESOURCE_MANAGER_HANDLE = std::ptr::null_mut();
    // SAFETY: no callbacks, no name; the handle is freed below.
    let ok = unsafe {
        AuthzInitializeResourceManager(
            AUTHZ_RM_FLAG_NO_AUDIT,
            None,
            None,
            None,
            std::ptr::null(),
            &mut manager,
        )
    };
    if ok == 0 {
        return false;
    }
    let mut context: AUTHZ_CLIENT_CONTEXT_HANDLE = std::ptr::null_mut();
    // SAFETY: a valid SID and resource manager; the context is freed below.
    let ok = unsafe {
        AuthzInitializeContextFromSid(
            0,
            sid,
            manager,
            std::ptr::null(),
            LUID {
                LowPart: 0,
                HighPart: 0,
            },
            std::ptr::null(),
            &mut context,
        )
    };
    let member = ok != 0 && {
        let mut needed = 0u32;
        // SAFETY: the size query of a valid context.
        unsafe {
            AuthzGetInformationFromContext(
                context,
                AuthzContextInfoGroupsSids,
                0,
                &mut needed,
                std::ptr::null_mut(),
            )
        };
        let mut buffer = vec![0u64; (needed as usize).div_ceil(8).max(1)];
        // SAFETY: a buffer of `needed` bytes at least, aligned for TOKEN_GROUPS.
        let read = unsafe {
            AuthzGetInformationFromContext(
                context,
                AuthzContextInfoGroupsSids,
                u32::try_from(buffer.len() * 8).unwrap_or(0),
                &mut needed,
                buffer.as_mut_ptr().cast(),
            )
        };
        read != 0 && {
            // SAFETY: Authz wrote a TOKEN_GROUPS with GroupCount entries at the start of the buffer.
            let groups = buffer.as_ptr().cast::<TOKEN_GROUPS>();
            let count = unsafe { (*groups).GroupCount } as usize;
            let first =
                unsafe { std::ptr::addr_of!((*groups).Groups).cast::<SID_AND_ATTRIBUTES>() };
            (0..count).any(|index| {
                // SAFETY: within the GroupCount entries Authz wrote.
                let group = unsafe { &*first.add(index) };
                unsafe { IsWellKnownSid(group.Sid, WinBuiltinAdministratorsSid) != 0 }
            })
        }
    };
    // SAFETY: handles this function opened.
    unsafe {
        if !context.is_null() {
            AuthzFreeContext(context);
        }
        AuthzFreeResourceManager(manager);
    }
    member
}

/// Who is trusted besides SYSTEM and the Administrators group: `also` (a SID, or null), and, when
/// `members`, any account that is a member of the Administrators group.
fn trusted_as(sid: PSID, also: PSID, members: bool) -> bool {
    trusted(sid, also) || (members && is_administrator(sid))
}

/// The owner and DACL rules of the module, over a security descriptor.
///
/// # Safety
/// `descriptor` is a valid security descriptor (owner and DACL present).
pub unsafe fn check_descriptor(descriptor: PSECURITY_DESCRIPTOR) -> Result<(), String> {
    check_descriptor_trusting(descriptor, std::ptr::null_mut(), false)
}

/// [`check_descriptor`] with `also` (a SID) trusted besides SYSTEM and the Administrators, and,
/// when `members`, every member of the Administrators group as well: on a Windows client edition
/// the default owner of what an administrator creates is his own account, not the group.
///
/// # Safety
/// `descriptor` is a valid security descriptor (owner and DACL present); `also` is null or a
/// valid SID.
unsafe fn check_descriptor_trusting(
    descriptor: PSECURITY_DESCRIPTOR,
    also: PSID,
    members: bool,
) -> Result<(), String> {
    let mut owner: PSID = std::ptr::null_mut();
    let mut defaulted = 0;
    if GetSecurityDescriptorOwner(descriptor, &mut owner, &mut defaulted) == 0 || owner.is_null() {
        return Err("it has no owner".into());
    }
    if !trusted_as(owner, also, members) {
        return Err(if members {
            "it is not owned by SYSTEM, the Administrators group or a member of it".into()
        } else {
            "it is not owned by SYSTEM or the Administrators group".into()
        });
    }
    let mut present = 0;
    let mut dacl: *mut ACL = std::ptr::null_mut();
    if GetSecurityDescriptorDacl(descriptor, &mut present, &mut dacl, &mut defaulted) == 0 {
        return Err("its DACL cannot be read".into());
    }
    if present == 0 || dacl.is_null() {
        return Err("it has no DACL: everyone may write it".into());
    }
    for index in 0..u32::from((*dacl).AceCount) {
        let mut ace: *mut core::ffi::c_void = std::ptr::null_mut();
        if GetAce(dacl, index, &mut ace) == 0 || ace.is_null() {
            return Err("its DACL cannot be read".into());
        }
        let header = &*(ace as *const ACE_HEADER);
        if u32::from(header.AceFlags) & INHERIT_ONLY_ACE != 0 {
            continue;
        }
        let kind = u32::from(header.AceType);
        if matches!(
            kind,
            ACCESS_DENIED_ACE_TYPE
                | ACCESS_DENIED_OBJECT_ACE_TYPE
                | ACCESS_DENIED_CALLBACK_ACE_TYPE
                | ACCESS_DENIED_CALLBACK_OBJECT_ACE_TYPE
        ) {
            continue;
        }
        // Every allow ACE has its mask right after the header.
        let mask = *((ace as *const u8).add(4) as *const u32);
        if mask & WRITE_RIGHTS == 0 {
            continue;
        }
        // A plain allow ACE has its SID after the mask; any other allow type with a write
        // right is refused as it is.
        let grants_other = kind != ACCESS_ALLOWED_ACE_TYPE
            || !trusted_as((ace as *mut u8).add(8).cast(), also, members);
        if grants_other {
            return Err(format!(
                "its DACL lets someone other than SYSTEM and the Administrators change it (access mask {mask:#x})"
            ));
        }
    }
    Ok(())
}

/// The user of this process's token, as a buffer holding a `TOKEN_USER` (its SID points into it).
fn process_user() -> Option<Vec<u64>> {
    let mut token: HANDLE = std::ptr::null_mut();
    // SAFETY: the pseudo-handle of this process; the token is closed below.
    if unsafe { OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &mut token) } == 0 {
        return None;
    }
    let mut buffer = vec![0u64; 64];
    let mut needed = 0u32;
    // SAFETY: a buffer of the size given, 8-byte aligned for TOKEN_USER.
    let ok = unsafe {
        GetTokenInformation(
            token,
            TokenUser,
            buffer.as_mut_ptr().cast(),
            u32::try_from(buffer.len() * 8).unwrap_or(0),
            &mut needed,
        )
    };
    // SAFETY: our own token handle.
    unsafe { CloseHandle(token) };
    (ok != 0).then_some(buffer)
}

/// Whether nobody but SYSTEM, the Administrators (the group or a member of it, the owner of what an
/// administrator creates on a client edition) and this process's account could have written
/// `path`, a folder or a file of the `local` Vector folder (#2118 part 8): not a reparse point, a
/// file with one name only (a hard link's other name may be anywhere), and the owner and DACL
/// rules of the module. `Err` says why not, to follow the path.
pub fn check_entry(path: &Path) -> Result<(), String> {
    let entry = OpenOptions::new()
        .access_mode(READ_CONTROL)
        .share_mode(FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE)
        .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_BACKUP_SEMANTICS)
        .open(path)
        .map_err(|error| format!("it cannot be read: {error}"))?;
    let facts = Facts::of(&entry).map_err(|error| format!("it cannot be read: {error}"))?;
    if facts.is_link() {
        return Err("it is a link (a reparse point)".into());
    }
    if !facts.directory && facts.links > 1 {
        return Err(format!(
            "it has {} names (a hard link): its other names may be written elsewhere",
            facts.links
        ));
    }
    let user = process_user().ok_or("it cannot be judged: this process's account is unknown")?;
    // SAFETY: GetTokenInformation wrote a TOKEN_USER at the start of the buffer.
    let also = unsafe { (*user.as_ptr().cast::<TOKEN_USER>()).User.Sid };
    let mut descriptor: PSECURITY_DESCRIPTOR = std::ptr::null_mut();
    // SAFETY: our own handle; the descriptor is freed below.
    let code = unsafe {
        GetSecurityInfo(
            entry.as_raw_handle() as HANDLE,
            SE_FILE_OBJECT,
            OWNER_SECURITY_INFORMATION | DACL_SECURITY_INFORMATION,
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            &mut descriptor,
        )
    };
    if code != 0 {
        return Err(format!(
            "it cannot be judged: {}",
            std::io::Error::from_raw_os_error(code as i32)
        ));
    }
    // SAFETY: the descriptor GetSecurityInfo returned; `also` points into `user`, alive here.
    let checked = unsafe { check_descriptor_trusting(descriptor, also, true) };
    // SAFETY: allocated by GetSecurityInfo with LocalAlloc.
    unsafe { LocalFree(descriptor) };
    checked
}

/// Read the policy from `path` for `platform` (see the module).
pub fn read_policy(path: &Path, platform: Platform) -> Result<Policy, String> {
    let refused = |why: &str| {
        Err(format!(
            "{} is not used: {why}; nothing is applied or deleted until it is fixed",
            path.display()
        ))
    };
    let file = match OpenOptions::new()
        .access_mode(GENERIC_READ | READ_CONTROL)
        .share_mode(FILE_SHARE_READ)
        .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT)
        .open(path)
    {
        Ok(file) => file,
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => {
            return Ok(Policy::defaults_for(platform))
        }
        Err(error) => return Err(format!("cannot read {}: {error}", path.display())),
    };
    let facts =
        Facts::of(&file).map_err(|error| format!("cannot stat {}: {error}", path.display()))?;
    if facts.is_link() {
        return refused("it is a link (a reparse point)");
    }
    if facts.directory {
        return refused("it is a folder");
    }
    if facts.links != 1 {
        return refused(&format!("it has {} names (hard links)", facts.links));
    }
    if facts.size > MAX_BYTES {
        return refused(&format!("it is larger than {MAX_BYTES} bytes"));
    }
    let mut descriptor: PSECURITY_DESCRIPTOR = std::ptr::null_mut();
    let (mut owner, mut dacl): (PSID, *mut ACL) = (std::ptr::null_mut(), std::ptr::null_mut());
    // SAFETY: our own handle; the descriptor is freed below.
    let code = unsafe {
        GetSecurityInfo(
            file.as_raw_handle() as HANDLE,
            SE_FILE_OBJECT,
            OWNER_SECURITY_INFORMATION | DACL_SECURITY_INFORMATION,
            &mut owner,
            std::ptr::null_mut(),
            &mut dacl,
            std::ptr::null_mut(),
            &mut descriptor,
        )
    };
    if code != 0 {
        return Err(format!(
            "cannot read the security of {}: {}",
            path.display(),
            std::io::Error::from_raw_os_error(code as i32)
        ));
    }
    // SAFETY: the descriptor GetSecurityInfo returned.
    let checked = unsafe { check_descriptor(descriptor) };
    // SAFETY: allocated by GetSecurityInfo with LocalAlloc.
    unsafe { LocalFree(descriptor) };
    if let Err(why) = checked {
        return refused(&why);
    }
    let mut text = String::new();
    (&file)
        .take(MAX_BYTES)
        .read_to_string(&mut text)
        .map_err(|error| format!("cannot read {}: {error}", path.display()))?;
    Policy::parse_for(&text, platform)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::win::handles::tests::scratch;
    use crate::win::handles::wide;
    use std::ffi::OsStr;
    use std::fs;
    use windows_sys::Win32::Security::Authorization::{
        ConvertStringSecurityDescriptorToSecurityDescriptorW, SDDL_REVISION_1,
    };

    fn sddl(text: &str) -> Result<(), String> {
        sddl_trusting(text, false)
    }

    /// [`sddl`], trusting the members of the Administrators group when `members` (the `local`
    /// folder's rule).
    fn sddl_trusting(text: &str, members: bool) -> Result<(), String> {
        let text = wide(OsStr::new(text));
        let mut descriptor: PSECURITY_DESCRIPTOR = std::ptr::null_mut();
        // SAFETY: a NUL-terminated SDDL string; the descriptor is freed below.
        let ok = unsafe {
            ConvertStringSecurityDescriptorToSecurityDescriptorW(
                text.as_ptr(),
                SDDL_REVISION_1,
                &mut descriptor,
                std::ptr::null_mut(),
            )
        };
        assert_ne!(ok, 0, "bad SDDL");
        // SAFETY: a valid descriptor.
        let checked =
            unsafe { check_descriptor_trusting(descriptor, std::ptr::null_mut(), members) };
        // SAFETY: allocated by the conversion with LocalAlloc.
        unsafe { LocalFree(descriptor) };
        checked
    }

    /// Sets the owner and DACL of `path` to those of `text` (SDDL), the DACL protected.
    fn set_descriptor(path: &Path, text: &str) {
        use windows_sys::Win32::Security::Authorization::SetNamedSecurityInfoW;
        use windows_sys::Win32::Security::{
            GetSecurityDescriptorDacl, GetSecurityDescriptorOwner, DACL_SECURITY_INFORMATION,
            OWNER_SECURITY_INFORMATION, PROTECTED_DACL_SECURITY_INFORMATION,
        };
        let sddl_text = wide(OsStr::new(text));
        let mut descriptor: PSECURITY_DESCRIPTOR = std::ptr::null_mut();
        // SAFETY: a NUL-terminated SDDL string; the descriptor is freed below.
        let ok = unsafe {
            ConvertStringSecurityDescriptorToSecurityDescriptorW(
                sddl_text.as_ptr(),
                SDDL_REVISION_1,
                &mut descriptor,
                std::ptr::null_mut(),
            )
        };
        assert_ne!(ok, 0, "bad SDDL");
        let mut owner = std::ptr::null_mut();
        let mut owner_defaulted = 0;
        let mut present = 0;
        let mut dacl = std::ptr::null_mut();
        let mut dacl_defaulted = 0;
        // SAFETY: a valid descriptor; the out pointers point into it.
        unsafe {
            assert_ne!(
                GetSecurityDescriptorOwner(descriptor, &mut owner, &mut owner_defaulted),
                0
            );
            assert_ne!(
                GetSecurityDescriptorDacl(descriptor, &mut present, &mut dacl, &mut dacl_defaulted),
                0
            );
        }
        let name = wide(path.as_os_str());
        // SAFETY: a NUL-terminated path; owner and DACL live in the descriptor until it is freed.
        let status = unsafe {
            SetNamedSecurityInfoW(
                name.as_ptr(),
                SE_FILE_OBJECT,
                OWNER_SECURITY_INFORMATION
                    | DACL_SECURITY_INFORMATION
                    | PROTECTED_DACL_SECURITY_INFORMATION,
                owner,
                std::ptr::null_mut(),
                dacl,
                std::ptr::null_mut(),
            )
        };
        // SAFETY: allocated by the conversion with LocalAlloc.
        unsafe { LocalFree(descriptor) };
        assert_eq!(status, 0, "SetNamedSecurityInfoW {text}");
    }

    /// The owner and DACL rules, on descriptors written as SDDL: no elevation needed.
    #[test]
    fn only_system_and_administrators_may_own_or_change_it() {
        // What W1's protected %ProgramData%\HSM gives a new file, and readers besides.
        sddl("O:BAG:SYD:P(A;;FA;;;SY)(A;;FA;;;BA)").unwrap();
        sddl("O:SYG:SYD:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;FR;;;BU)(A;;FR;;;WD)").unwrap();
        // An inherit-only ACE does not apply to the file; a deny never grants.
        sddl("O:BAG:SYD:(A;;FA;;;SY)(A;OICIIO;FA;;;CO)(D;;FA;;;BU)").unwrap();
        for (descriptor, why) in [
            ("O:BUG:SYD:P(A;;FA;;;SY)(A;;FA;;;BA)", "owned by"), // a foreign owner
            ("O:WDG:SYD:P(A;;FA;;;SY)", "owned by"),
            ("O:BAG:SYD:P(A;;FA;;;SY)(A;;FW;;;BU)", "DACL"), // a write ACE
            ("O:BAG:SYD:P(A;;FA;;;SY)(A;;0x4;;;AU)", "DACL"), // append only
            ("O:BAG:SYD:P(A;;FA;;;SY)(A;;SD;;;BU)", "DACL"), // delete
            ("O:BAG:SYD:P(A;;FA;;;SY)(A;;WD;;;BU)", "DACL"), // WRITE_DAC
            ("O:BAG:SYD:P(A;;FA;;;SY)(A;;WO;;;BU)", "DACL"), // WRITE_OWNER
            ("O:BAG:SYD:P(A;;FA;;;SY)(A;;GA;;;WD)", "DACL"), // GENERIC_ALL
            ("O:BAG:SYD:P(A;;FA;;;SY)(A;;GW;;;IU)", "DACL"), // GENERIC_WRITE
            ("O:BAG:SYD:NO_ACCESS_CONTROL", "no DACL"),      // a NULL DACL
        ] {
            let error = sddl(descriptor).unwrap_err();
            assert!(error.contains(why), "{descriptor}: {error}");
        }
    }

    /// This process's account as SDDL takes it (`S-1-5-21-...`).
    fn own_sid() -> String {
        use windows_sys::Win32::Security::Authorization::ConvertSidToStringSidW;
        let user = process_user().unwrap();
        // SAFETY: GetTokenInformation wrote a TOKEN_USER at the start of the buffer.
        let sid = unsafe { (*user.as_ptr().cast::<TOKEN_USER>()).User.Sid };
        let mut text: windows_sys::core::PWSTR = std::ptr::null_mut();
        // SAFETY: a valid SID; the string is freed below.
        assert_ne!(unsafe { ConvertSidToStringSidW(sid, &mut text) }, 0);
        // SAFETY: a NUL-terminated string from LocalAlloc.
        let value = unsafe {
            let length = (0..).take_while(|&i| *text.add(i) != 0).count();
            String::from_utf16_lossy(std::slice::from_raw_parts(text, length))
        };
        // SAFETY: allocated by the conversion with LocalAlloc.
        unsafe { LocalFree(text.cast()) };
        value
    }

    /// On a Windows client edition an administrator's new file is owned by his own account
    /// (#2118 part 8): the `local` folder trusts an owner or a writer that is a member of the
    /// Administrators group, as Authz computes it; the policy file, which the agent writes, does
    /// not. Unelevated: this account, a member or not (as `whoami /groups` lists it), stands for
    /// one; a group's SID is never taken for a member.
    #[test]
    fn a_member_of_the_administrators_may_own_or_change_a_local_entry_not_the_policy_file() {
        let whoami = Path::new(&std::env::var("SystemRoot").unwrap()).join(r"System32\whoami.exe");
        let output = std::process::Command::new(whoami)
            .args(["/groups", "/fo", "csv"])
            .output()
            .unwrap();
        assert!(output.status.success(), "whoami /groups");
        let member = String::from_utf8_lossy(&output.stdout).contains("S-1-5-32-544");
        let me = own_sid();
        let owned = format!("O:{me}G:SYD:P(A;;FA;;;SY)(A;;FA;;;BA)");
        let writer = format!("O:BAG:SYD:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;FW;;;{me})");
        for descriptor in [&owned, &writer] {
            assert_eq!(
                sddl_trusting(descriptor, true).is_ok(),
                member,
                "{descriptor} (member: {member})"
            );
            assert!(sddl(descriptor).is_err(), "the policy file: {descriptor}");
        }
        let error = sddl_trusting("O:BUG:SYD:P(A;;FA;;;SY)(A;;FA;;;BA)", true).unwrap_err();
        assert!(error.contains("a member of it"), "{error}");
        assert!(sddl_trusting("O:BAG:SYD:P(A;;FA;;;SY)(A;;FW;;;BU)", true).is_err());
    }

    fn platform(dir: &Path) -> Platform {
        Platform::windows(dir.to_str().unwrap()).unwrap()
    }

    /// Real files, without elevation: a missing file is the defaults; a file of this (non-admin)
    /// user, a hard-linked one and a link are refused.
    #[test]
    fn a_policy_file_any_user_could_write_is_refused() {
        let dir = scratch("policy");
        let path = dir.join("logs-policy.json");
        assert_eq!(
            read_policy(&path, platform(&dir)).unwrap(),
            Policy::defaults_for(platform(&dir))
        );
        fs::write(&path, b"{}").unwrap();
        // Created by this user: owned by it (non-elevated) and writable by it (the temp folder's
        // ACL) — refused either way.
        let error = read_policy(&path, platform(&dir)).unwrap_err();
        assert!(error.contains("is not used"), "{error}");
        fs::hard_link(&path, dir.join("other-name.json")).unwrap();
        let error = read_policy(&path, platform(&dir)).unwrap_err();
        assert!(error.contains("2 names"), "{error}");
        fs::remove_file(dir.join("other-name.json")).unwrap();
        let link = dir.join("linked-policy.json");
        if std::os::windows::fs::symlink_file(&path, &link).is_ok() {
            let error = read_policy(&link, platform(&dir)).unwrap_err();
            assert!(error.contains("link"), "{error}");
        } else {
            eprintln!("no symbolic link here (no privilege): the elevated test covers it");
        }
        fs::remove_dir_all(&dir).unwrap();
    }

    /// With elevation: a file owned by the Administrators group with a protected SYSTEM +
    /// Administrators DACL is read; a write ACE for Users or a symbolic link is refused.
    #[test]
    #[ignore = "needs an elevated shell: setting the owner to Administrators and making a symbolic link"]
    fn an_administrators_policy_file_is_read_and_a_write_ace_refuses_it() {
        let dir = scratch("policy-elevated");
        let path = dir.join("logs-policy.json");
        fs::write(&path, br#"{"sinkHosts": ["logs.example.com"]}"#).unwrap();
        let icacls = |args: &[&str]| {
            let status = std::process::Command::new("icacls")
                .arg(&path)
                .args(args)
                .stdout(std::process::Stdio::null())
                .status()
                .unwrap();
            assert!(status.success(), "icacls {args:?}");
        };
        // The exact owner and protected DACL: a file in a folder that passes nothing on gets its
        // creator's default DACL as explicit ACEs, which /inheritance:r would not remove.
        set_descriptor(&path, "O:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;FR;;;BU)");
        let policy = read_policy(&path, platform(&dir)).unwrap();
        assert_eq!(policy.sink_hosts, vec!["logs.example.com".to_string()]);
        icacls(&["/grant", "*S-1-5-32-545:W"]);
        assert!(read_policy(&path, platform(&dir))
            .unwrap_err()
            .contains("DACL"));
        let link = dir.join("linked-policy.json");
        std::os::windows::fs::symlink_file(&path, &link).unwrap();
        assert!(read_policy(&link, platform(&dir))
            .unwrap_err()
            .contains("link"));
        let _ = fs::remove_dir_all(&dir);
    }
}
