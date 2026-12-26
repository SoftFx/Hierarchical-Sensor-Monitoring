# Vector's account and the security under %ProgramData%\HSM, for real (product logs, #2040, part W2
# step 4). Everything goes to a scratch %ProgramData% and install folder, and the service is
# HsmVectorSmoke, never HsmVector: a machine with a real agent and Vector (or a running HSMAgent) is
# not touched. The agent's own code does the work, through hsm_agent_vector_smoke_tool.
#
#   pwsh src/agent/tests/product_logs_smoke.ps1 -Tool <build>\Debug\hsm_agent_vector_smoke_tool.exe `
#        -Vector <folder with bin\vector.exe> [-Cargo <src\probe-linux>]
#
# Unelevated (always):
#   1. prepare-as-user: the state directory, HSM\logs and the policy file, with this account standing in
#      for Administrators; tests/windows_agent_state.rs (cargo, ignored tests) then runs the Windows
#      layer over them: the restricted `vector validate` reads config\ and shared\secrets.json (and not
#      with a no-read-up label: the fail-first), the policy file is the Windows defaults, its
#      descriptor passes policy_file.rs and the file itself is refused (this account owns it).
# Elevated (skipped, with a line saying so, when the shell is not):
#   2. install: HsmVectorSmoke runs as NT SERVICE\HsmVectorSmoke (sc qc), with SeChangeNotifyPrivilege
#      only (sc qprivs), an unrestricted SID (sc qsidtype); every folder has exactly the descriptor of
#      vector_acl.hpp; the cargo tests again, now with read_policy accepting the file.
#   3. Vector started as the service reads a file under HSM\logs, resolves a login from shared\ and
#      writes to metrics\ and data\ as its own account.
#   4. The write-restricted SID experiment (ADR-0026 point 18): reported, never a failure.
#   5. uninstall: no service, no config\, incoming\, shared\, staging\, handover\, metrics\, applied.json; data\,
#      HSM\logs and the policy file stay, data\ and the HSM\logs root without an ACE of the service's SID,
#      and what is below HSM\logs untouched (its inherited copies stay: inert once the service is gone).
param(
    [Parameter(Mandatory = $true)] [string] $Tool,
    [Parameter(Mandatory = $true)] [string] $Vector,
    [string] $Cargo = (Join-Path $PSScriptRoot '..\..\probe-linux'),
    [string] $Service = 'HsmVectorSmoke'
)

$ErrorActionPreference = 'Stop'
$Tool = (Resolve-Path $Tool).Path
$Vector = (Resolve-Path $Vector).Path
$Cargo = (Resolve-Path $Cargo).Path
$vectorExe = Join-Path $Vector 'bin\vector.exe'
if (-not (Test-Path $vectorExe)) { throw "$vectorExe is missing" }

# The layer refuses 8.3 names, so the long form of %TEMP%.
$temp = (Get-Item -LiteralPath ([IO.Path]::GetTempPath())).FullName.TrimEnd('\')
$elevated = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)

function Invoke-Tool([string[]] $arguments) {
    & $Tool @arguments
    if ($LASTEXITCODE -ne 0) { throw "hsm_agent_vector_smoke_tool $($arguments -join ' ') failed ($LASTEXITCODE)" }
}

function Invoke-LayerTests([string] $programData, [bool] $asAdmin) {
    $env:HSM_SMOKE_PROGRAM_DATA = $programData
    $env:HSM_VECTOR_BIN = $vectorExe
    $env:HSM_SMOKE_POLICY_SDDL = (& $Tool sddl policy $Service | Out-String).Trim()
    $env:HSM_SMOKE_ELEVATED = if ($asAdmin) { '1' } else { '0' }
    Push-Location $Cargo
    try {
        & cargo test -q -p hsm-linux-probe-logs --test windows_agent_state -- --include-ignored --test-threads 1
        if ($LASTEXITCODE -ne 0) { throw "tests/windows_agent_state.rs failed ($LASTEXITCODE)" }
    }
    finally { Pop-Location }
}

function New-Scratch([string] $tag) {
    $dir = Join-Path $temp "hsm-product-logs-smoke-$tag-$PID"
    if (Test-Path $dir) { Remove-Item -LiteralPath $dir -Recurse -Force }
    New-Item -ItemType Directory -Path $dir | Out-Null
    return $dir
}

# --- 1. unelevated --------------------------------------------------------------------------------
$pd = New-Scratch 'user'
try {
    Invoke-Tool @('prepare-as-user', $pd, $Service)
    Invoke-LayerTests $pd $false
}
finally { Remove-Item -LiteralPath $pd -Recurse -Force -ErrorAction SilentlyContinue }
Write-Host "product logs smoke, unelevated part: ok"

if (-not $elevated) {
    Write-Host "product logs smoke, elevated part (service $Service, sc qprivs/qsidtype, folder descriptors, Vector as its account, uninstall): SKIPPED, the shell is not elevated"
    exit 0
}

# --- 2. install ------------------------------------------------------------------------------------
if (Get-Service -Name $Service -ErrorAction SilentlyContinue) { throw "setup: $Service already exists on this machine" }
# Under %ProgramData%, not %TEMP%: Vector expands its --config-dir as a glob, which opens every folder
# on the way, and a profile folder is not one the account may open.
$temp = $env:ProgramData
$pd = New-Scratch 'admin'
$install = Join-Path (New-Scratch 'bin') 'vector'
$root = Join-Path $pd 'HSM'
$state = Join-Path $root 'vector'
$logs = Join-Path $root 'logs'
$policy = Join-Path $root 'logs-policy.json'
$sid = (New-Object Security.Principal.NTAccount("NT SERVICE\$Service"))
try {
    Invoke-Tool @('install', $pd, $install, $Service, $Vector)
    $sid = $sid.Translate([Security.Principal.SecurityIdentifier]).Value

    $qc = (sc.exe qc $Service | Out-String); Write-Host $qc
    if ($qc -notmatch "SERVICE_START_NAME\s*:\s*NT SERVICE\\$Service") { throw "$Service does not run as NT SERVICE\$Service" }
    $qprivs = (sc.exe qprivs $Service | Out-String); Write-Host $qprivs
    $privileges = [regex]::Matches($qprivs, 'Se\w+Privilege') | ForEach-Object { $_.Value }
    if (($privileges -join ',') -ne 'SeChangeNotifyPrivilege') { throw "$Service privileges are '$($privileges -join ',')', not SeChangeNotifyPrivilege only" }
    $qsidtype = (sc.exe qsidtype $Service | Out-String); Write-Host $qsidtype
    if ($qsidtype -notmatch 'SERVICE_SID_TYPE\s*:\s*UNRESTRICTED') { throw "$Service SID type is not unrestricted" }

    # A descriptor as Windows evaluates it: owner, control flags, then the deny ACEs and the allow ACEs
    # each as a set. The order inside each group does not change access, and Windows' own ACL builders
    # may reorder it; a deny after an allow does, so such a DACL is reported as it is and never matches.
    function Get-CanonicalSddl([string] $sddl) {
        if ($sddl -notmatch '^(?<head>O:.*?D:[A-Z]*)(?<aces>(\([^)]*\))*)$') { return $sddl }
        $head = $Matches['head']
        $aces = @([regex]::Matches($Matches['aces'], '\(([^)]*)\)') | ForEach-Object { $_.Groups[1].Value })
        # Only plain allow and deny ACEs are regrouped; any other type (object, callback, audit) is compared as written.
        if (@($aces | Where-Object { -not ($_.StartsWith('A;') -or $_.StartsWith('D;')) }).Count -gt 0) { return $sddl }
        $firstAllow = [array]::FindIndex([string[]] $aces, [Predicate[string]] { param($a) -not $a.StartsWith('D;') })
        if ($firstAllow -ge 0 -and @($aces | Select-Object -Skip $firstAllow | Where-Object { $_.StartsWith('D;') }).Count -gt 0) {
            return "$sddl (a deny ACE after an allow ACE)"
        }
        $deny = @($aces | Where-Object { $_.StartsWith('D;') } | Sort-Object)
        $allow = @($aces | Where-Object { -not $_.StartsWith('D;') } | Sort-Object)
        return $head + (($deny + $allow | ForEach-Object { "($_)" }) -join '')
    }
    # Every folder: owner and DACL exactly as vector_acl.hpp builds them (compared in .NET's SDDL form).
    function Get-Expected([string] $which) {
        $text = (& $Tool sddl $which $Service | Out-String).Trim()
        return ([Security.AccessControl.RawSecurityDescriptor]::new($text)).GetSddlForm('Owner, Access')
    }
    function Assert-Descriptor([string] $path, [string] $which) {
        $actual = (Get-Acl -LiteralPath $path).GetSecurityDescriptorSddlForm('Owner, Access')
        $expected = Get-Expected $which
        if ((Get-CanonicalSddl $actual) -ne (Get-CanonicalSddl $expected)) { throw "$path is $actual, expected $expected (ACE order inside the deny and the allow group ignored)" }
        Write-Host "$path ok: $actual"
    }
    Assert-Descriptor $state 'state-dir'
    Assert-Descriptor (Join-Path $state 'config') 'zone-read'
    Assert-Descriptor (Join-Path $state 'local') 'zone-read'
    Assert-Descriptor (Join-Path $state 'incoming') 'zone-read'
    Assert-Descriptor (Join-Path $state 'shared') 'zone-read'
    Assert-Descriptor (Join-Path $state 'data') 'zone-write'
    Assert-Descriptor (Join-Path $state 'metrics') 'zone-write'
    Assert-Descriptor (Join-Path $state 'staging') 'zone-private'
    Assert-Descriptor (Join-Path $state 'handover') 'zone-private'
    Assert-Descriptor $logs 'logs'
    Assert-Descriptor $policy 'policy'

    Invoke-LayerTests $pd $true

    # --- 3. Vector as its own account --------------------------------------------------------------
    Get-ChildItem -LiteralPath (Join-Path $state 'config') -File | Remove-Item -Force
    $app = Join-Path $logs 'smoke'
    New-Item -ItemType Directory -Path $app | Out-Null
    $line = 'product logs smoke ' + ('x' * 300)
    Set-Content -LiteralPath (Join-Path $app 'app.log') -Value $line -Encoding ascii
    [IO.File]::WriteAllText((Join-Path $state 'shared\secrets.json'), '{"name": "smoke-out"}')
    $appBefore = (Get-Acl -LiteralPath $app).GetSecurityDescriptorSddlForm('Access')
    $out = Join-Path $state 'metrics\smoke-out.log'
    $config = @{
        data_dir = (Join-Path $state 'data')
        secret   = @{ store = @{ type = 'file'; path = (Join-Path $state 'shared\secrets.json') } }
        sources  = @{ smoke_in = @{ type = 'file'; include = @((Join-Path $app '*.log')); read_from = 'beginning' } }
        sinks    = @{ smoke_out = @{ type = 'file'; inputs = @('smoke_in'); path = (Join-Path $state 'metrics\SECRET[store.name].log'); encoding = @{ codec = 'text' } } }
    } | ConvertTo-Json -Depth 6
    [IO.File]::WriteAllText((Join-Path $state 'config\00-smoke.json'), $config)

    function Test-VectorRun([int] $seconds) {
        if (Test-Path $out) { Remove-Item -LiteralPath $out -Force }
        Remove-Item -LiteralPath (Join-Path $state 'data\*') -Recurse -Force -ErrorAction SilentlyContinue
        Start-Service -Name $Service
        $deadline = (Get-Date).AddSeconds($seconds)
        while ((Get-Date) -lt $deadline) {
            if ((Test-Path $out) -and ((Get-Content -LiteralPath $out -Raw) -match 'product logs smoke')) { return $true }
            if ((Get-Service -Name $Service).Status -eq 'Stopped') { return $false }
            Start-Sleep -Milliseconds 500
        }
        return $false
    }

    if (-not (Test-VectorRun 60)) {
        Get-WinEvent -LogName System -MaxEvents 10 | Format-List TimeCreated, ProviderName, Message | Out-String | Write-Host
        throw "Vector as $Service did not copy the HSM\logs line to metrics\"
    }
    $owner = (Get-Acl -LiteralPath $out).GetOwner([Security.Principal.SecurityIdentifier]).Value
    if ($owner -ne $sid) { throw "metrics\smoke-out.log is owned by $owner, not $Service ($sid)" }
    # Vector writes its checkpoints on a timer, after the line it copied: wait for them.
    $checkpointDeadline = (Get-Date).AddSeconds(20)
    while (-not (Get-ChildItem -LiteralPath (Join-Path $state 'data') -Recurse -File) -and (Get-Date) -lt $checkpointDeadline) { Start-Sleep -Milliseconds 500 }
    if (-not (Get-ChildItem -LiteralPath (Join-Path $state 'data') -Recurse -File)) { throw "Vector wrote nothing (its checkpoints) to data\ within 20 s of copying the line" }
    Write-Host "Vector as NT SERVICE\$Service read HSM\logs and shared\, wrote metrics\ and data\: ok"
    Stop-Service -Name $Service

    # --- 4. write-restricted experiment (reported) -------------------------------------------------
    sc.exe sidtype $Service restricted | Out-Null
    $ran = Test-VectorRun 30
    $status = (Get-Service -Name $Service).Status
    Write-Host "EXPERIMENT write-restricted SID: Vector ${status}; copied the line to metrics\: $ran"
    if ($status -ne 'Stopped') { Stop-Service -Name $Service }
    sc.exe sidtype $Service unrestricted | Out-Null

    # --- 5. uninstall ------------------------------------------------------------------------------
    Invoke-Tool @('uninstall', $pd, $install, $Service)
    if (Get-Service -Name $Service -ErrorAction SilentlyContinue) { throw "the uninstall left $Service" }
    foreach ($gone in 'config', 'incoming', 'shared', 'staging', 'handover', 'metrics', 'applied.json') {
        if (Test-Path (Join-Path $state $gone)) { throw "the uninstall left $gone" }
    }
    # The local folder (#2118 part 8) is the administrator's: kept, like Vector's read positions.
    foreach ($kept in (Join-Path $state 'data'), (Join-Path $state 'local'), $logs, $policy) {
        if (-not (Test-Path $kept)) { throw "the uninstall removed $kept" }
    }
    foreach ($path in @((Join-Path $state 'data'), (Join-Path $state 'local'), $logs)) {
        $sddl = (Get-Acl -LiteralPath $path).GetSecurityDescriptorSddlForm('Access')
        if ($sddl.Contains($sid)) { throw "$path still has an ACE of $Service after the uninstall: $sddl" }
    }
    if ((Get-Acl -LiteralPath $app).GetSecurityDescriptorSddlForm('Access') -ne $appBefore) { throw "the uninstall walked below HSM\logs" }
    Write-Host "product logs smoke, elevated part: ok"
}
finally {
    if (Get-Service -Name $Service -ErrorAction SilentlyContinue) {
        Stop-Service -Name $Service -Force -ErrorAction SilentlyContinue
        sc.exe delete $Service | Out-Null
    }
    Remove-Item -LiteralPath $pd -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath (Split-Path -Parent $install) -Recurse -Force -ErrorAction SilentlyContinue
}
