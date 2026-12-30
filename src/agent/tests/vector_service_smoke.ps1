# The agent's Vector as a real Windows service (product logs, #2040, parts W1 and W2 step 4). CI only: it registers,
# starts, updates and removes the service HsmVector, so it needs an elevated, disposable machine (the
# GitHub windows runner). agent-windows-build.yml and agent-release.yml run it after the agent's own
# service smoke. Never run it on a machine whose services matter.
#
#   pwsh src/agent/tests/vector_service_smoke.ps1 -Exe <built hsm-agent.exe> -Vector <fetch-vector.ps1 output>
#
# Checks, in order:
#   1. --install --vector-from: Vector copied beside the exe, HsmVector registered as NT SERVICE\HsmVector
#      with SeChangeNotifyPrivilege only and an unrestricted SID, manual start,
#      `--config-dir <config> --config-dir <local> --watch-config --threads 2`, restart on failure, NOT started;
#      %ProgramData%\HSM and the state dir %ProgramData%\HSM\vector are owned by Administrators with a
#      protected DACL of SYSTEM + Administrators, the state dir plus HsmVector's read of the folder itself
#      (not inherited); config and data add HsmVector (read, modify);
#      HSM\logs and HSM\logs-policy.json are there (tests/product_logs_smoke.ps1 checks every ACE).
#   2. With a configuration that reads HSM\logs\smoke\*.log, resolves a login from shared\ and writes to
#      metrics\, the service starts as NT SERVICE\HsmVector and copies the line (the output file owned by
#      the account); on a failure the registration, the ACLs, the SCM events and a LocalSystem start are
#      printed. Then the write-restricted SID experiment (reported, never a failure).
#   3. --install --vector-from again (an agent upgrade): the running service is stopped, the binary
#      replaced and the service running again with its start type and failure actions; the data dir
#      keeps what Vector wrote, the state dir is still secured (what was written there included).
#   4. --uninstall: no HsmVector, no Vector beside the exe, no config or shared dir; the data dir stays,
#      without HsmVector's ACE.
param(
    [Parameter(Mandatory = $true)] [string] $Exe,
    [Parameter(Mandatory = $true)] [string] $Vector
)

$ErrorActionPreference = 'Stop'

$service = 'HsmVector'
$installed = Join-Path (Split-Path -Parent $Exe) 'vector'
$state = Join-Path $env:ProgramData 'HSM\vector'
$config = Join-Path $state 'config'
$local = Join-Path $state 'local'
$data = Join-Path $state 'data'

function Invoke-Agent([string[]] $arguments) {
    & $Exe @arguments
    if ($LASTEXITCODE -ne 0) { throw "hsm-agent $($arguments -join ' ') failed ($LASTEXITCODE)" }
}

function Get-State() {
    $s = Get-Service -Name $service -ErrorAction SilentlyContinue
    if ($null -eq $s) { return 'absent' }
    return $s.Status.ToString()
}

function Wait-State([string] $expected, [int] $seconds = 30) {
    $deadline = (Get-Date).AddSeconds($seconds)
    while ((Get-State) -ne $expected) {
        if ((Get-Date) -gt $deadline) { throw "$service is $(Get-State), expected $expected" }
        Start-Sleep -Milliseconds 500
    }
}

# --- 1. install -----------------------------------------------------------------------------------
if ((Get-State) -ne 'absent') { throw "setup: $service already exists on this machine" }
Invoke-Agent @('--install', '--vector-from', $Vector)

$qc = (sc.exe qc $service | Out-String)
Write-Host $qc
if ($qc -notmatch 'DEMAND_START') { throw "$service must be registered with manual start until the agent configures it" }
if ($qc -notmatch 'SERVICE_START_NAME\s*:\s*NT SERVICE\\HsmVector') { throw "$service must run as NT SERVICE\HsmVector" }
$qprivs = (sc.exe qprivs $service | Out-String)
Write-Host $qprivs
$privileges = [regex]::Matches($qprivs, 'Se\w+Privilege') | ForEach-Object { $_.Value }
if (($privileges -join ',') -ne 'SeChangeNotifyPrivilege') { throw "$service privileges are '$($privileges -join ',')', not SeChangeNotifyPrivilege only" }
$qsidtype = (sc.exe qsidtype $service | Out-String)
Write-Host $qsidtype
if ($qsidtype -notmatch 'SERVICE_SID_TYPE\s*:\s*UNRESTRICTED') { throw "$service must have an unrestricted service SID" }
$expectedPath = '"' + (Join-Path $installed 'bin\vector.exe') + '" --config-dir "' + $config + '" --config-dir "' + $local + '" --watch-config --threads 2'
if (-not $qc.Contains($expectedPath)) { throw "$service command line is not: $expectedPath" }
$qfailure = (sc.exe qfailure $service | Out-String)
Write-Host $qfailure
if (($qfailure -split 'RESTART').Count - 1 -lt 3) { throw "$service must restart on failure" }
if ((Get-State) -ne 'Stopped') { throw "$service must not be started by the install" }
if (-not (Test-Path (Join-Path $installed 'NOTICE.txt')) -or -not (Test-Path (Join-Path $installed 'LICENSE.txt'))) {
    throw "the licence files are not beside the installed vector.exe"
}
if ((Get-FileHash (Join-Path $installed 'bin\vector.exe')).Hash -ne (Get-FileHash (Join-Path $Vector 'bin\vector.exe')).Hash) {
    throw "the installed vector.exe is not the fetched one"
}

if (-not (Test-Path $config) -or -not (Test-Path $data)) { throw "config and data dirs were not created" }

# Owner Administrators and SYSTEM + Administrators only: on %ProgramData%\HSM and the state dir a
# protected DACL. config and data have protected DACLs of their own that add HsmVector; what is inside
# only inherits. No wide principal anywhere: the store logins live there.
$wide = 'BUILTIN\\Users|\bEveryone\b|Authenticated Users|CREATOR OWNER|S-1-5-32-545(?!\d)|S-1-1-0(?!\d)|S-1-5-11(?!\d)|S-1-3-0(?!\d)'
function Assert-AdminOnly([string] $path, [bool] $protected) {
    $owner = (Get-Acl -LiteralPath $path).GetOwner([System.Security.Principal.SecurityIdentifier]).Value
    if ($owner -ne 'S-1-5-32-544') { throw "$path is owned by $owner, not BUILTIN\Administrators" }
    $acl = (icacls $path | Out-String)
    Write-Host $acl
    if ($acl -match $wide) { throw "$path grants a wide principal ($($Matches[0])); the store logins will live there" }
    if ($protected -and $acl -match '\(I\)') { throw "$path still inherits ACEs" }
    if (-not $protected -and $acl -notmatch '\(I\)') { throw "$path does not inherit the state dir's ACEs" }
}
function Assert-Vector([string] $path, [string] $rights) {
    $acl = (icacls $path | Out-String)
    if ($acl -notmatch "NT SERVICE\\HsmVector:(\(I\))?\(OI\)\(CI\)\($rights\)") { throw "$path does not give HsmVector ($rights): $acl" }
}
function Assert-StateSecured() {
    Assert-AdminOnly (Split-Path -Parent $state) $true
    Assert-AdminOnly $state $true
    Assert-AdminOnly $config $true
    Assert-AdminOnly $data $true
    Assert-Vector $config 'RX'
    Assert-Vector $data 'M'
    # The state dir itself: HsmVector reads the folder (it expands --config-dir as a glob), nothing
    # inherited from that grant.
    $acl = (icacls $state | Out-String)
    if ($acl -notmatch 'NT SERVICE\\HsmVector:\(RX\)') { throw "the state dir must give HsmVector read on the folder itself: $acl" }
    if ($acl -match 'NT SERVICE\\HsmVector:\((OI|CI)') { throw "the state dir must not hand HsmVector's read down: $acl" }
    if (-not (Test-Path (Join-Path $env:ProgramData 'HSM\logs') -PathType Container)) { throw "HSM\logs was not created" }
    if (-not (Test-Path (Join-Path $env:ProgramData 'HSM\logs-policy.json') -PathType Leaf)) { throw "HSM\logs-policy.json was not written" }
}
Assert-StateSecured

# --- 2. start under our registration --------------------------------------------------------------
# Vector as NT SERVICE\HsmVector reads a file under HSM\logs, resolves a login from shared\ and writes the
# line to metrics\ (and its read position to data\).
$shared = Join-Path $state 'shared'
$metrics = Join-Path $state 'metrics'
$app = Join-Path $env:ProgramData 'HSM\logs\smoke'
New-Item -ItemType Directory -Force -Path $app | Out-Null
Set-Content -LiteralPath (Join-Path $app 'app.log') -Value ('vector service smoke ' + ('x' * 300)) -Encoding ascii
[IO.File]::WriteAllText((Join-Path $shared 'secrets.json'), '{"name": "smoke-out"}')
$out = Join-Path $metrics 'smoke-out.log'
$base = @{
    data_dir = $data
    secret   = @{ store = @{ type = 'file'; path = (Join-Path $shared 'secrets.json') } }
    sources  = @{ smoke_in = @{ type = 'file'; include = @((Join-Path $app '*.log')); read_from = 'beginning' } }
    sinks    = @{ smoke_out = @{ type = 'file'; inputs = @('smoke_in'); path = (Join-Path $metrics 'SECRET[store.name].log'); encoding = @{ codec = 'text' } } }
} | ConvertTo-Json -Depth 6
[IO.File]::WriteAllText((Join-Path $config '00-smoke.json'), $base)

# Why HsmVector did not start. Vector in service mode drops its start-up error (vector_windows.rs: a
# failed prepare_start sets no status, so the SCM sees 1067), so: its registration, the ACLs on the way
# to what it reads and writes, the SCM's events, and the same registration as LocalSystem.
function Show-StartDiagnostics() {
    Write-Host '--- diagnostics: HsmVector did not start ---'
    foreach ($q in 'qc', 'qprivs', 'qsidtype', 'queryex') { sc.exe $q $service | Out-String | Write-Host }
    $paths = @()
    $p = Join-Path $installed 'bin\vector.exe'
    while ($p) { $paths += $p; $p = Split-Path -Parent $p }
    $paths += @($state, $config, (Join-Path $config '00-smoke.json'), $shared, $data, $metrics, $app)
    foreach ($path in $paths) { icacls $path 2>&1 | Out-String | Write-Host }
    Get-WinEvent -FilterHashtable @{ LogName = 'System'; Id = 7000, 7009, 7023, 7024, 7034, 7038, 7041; StartTime = (Get-Date).AddMinutes(-15) } -ErrorAction SilentlyContinue |
        Where-Object { $_.Message -match 'HSM Log Shipper|HsmVector' } | Format-List TimeCreated, Id, Message | Out-String | Write-Host
    sc.exe config $service obj= LocalSystem | Out-Null
    try { Start-Service -Name $service -ErrorAction Stop; Start-Sleep -Seconds 5; Write-Host "as LocalSystem: $(Get-State)" }
    catch { Write-Host "as LocalSystem it does not start either: $($_.Exception.Message)" }
    Stop-Service -Name $service -Force -ErrorAction SilentlyContinue
}

function Test-VectorCopies([int] $seconds, [string] $text = 'vector service smoke') {
    $deadline = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $deadline) {
        if ((Test-Path $out) -and ((Get-Content -LiteralPath $out -Raw) -match $text)) { return $true }
        if ((Get-State) -eq 'Stopped') { return $false }
        Start-Sleep -Milliseconds 500
    }
    return $false
}

try {
    Start-Service -Name $service
    Wait-State 'Running'
    if (-not (Test-VectorCopies 60)) { throw "Vector did not copy the HSM\logs line to metrics\ (state $(Get-State))" }
    if ((Get-State) -ne 'Running') { throw "$service stopped by itself" }
}
catch {
    $failure = $_.Exception.Message
    Show-StartDiagnostics
    throw "$service did not run as NT SERVICE\HsmVector: $failure"
}
$sid = (New-Object Security.Principal.NTAccount("NT SERVICE\$service")).Translate([Security.Principal.SecurityIdentifier]).Value
$owner = (Get-Acl -LiteralPath $out).GetOwner([Security.Principal.SecurityIdentifier]).Value
if ($owner -ne $sid) { throw "metrics\smoke-out.log is owned by $owner, not NT SERVICE\HsmVector ($sid)" }
Write-Host "Vector as NT SERVICE\HsmVector read HSM\logs and shared\, wrote metrics\ (owner $owner): ok"

# The write-restricted service SID (ADR-0026 point 18): an experiment, reported, never a failure.
Stop-Service -Name $service
Remove-Item -LiteralPath $out -Force
sc.exe sidtype $service restricted | Out-Null
# A new line: the read position in data\ is past the first one.
Add-Content -LiteralPath (Join-Path $app 'app.log') -Value ('restricted sid line ' + ('y' * 300)) -Encoding ascii
$ran = $false
try { Start-Service -Name $service -ErrorAction Stop; $ran = Test-VectorCopies 30 'restricted sid line' } catch { }
Write-Host "EXPERIMENT write-restricted SID: $(Get-State); copied the HSM\logs line to metrics\: $ran"
Stop-Service -Name $service -Force -ErrorAction SilentlyContinue
sc.exe sidtype $service unrestricted | Out-Null
Start-Service -Name $service
Wait-State 'Running'
$marker = Join-Path $data 'smoke-marker.txt'
Set-Content -Path $marker -Value 'kept across the update and the uninstall'

# --- 3. update ------------------------------------------------------------------------------------
Invoke-Agent @('--install', '--vector-from', $Vector)
Wait-State 'Running'
if (-not (Test-Path $marker)) { throw "the update lost the data dir" }
# The update disables the service and clears its failure actions for the swap; both come back.
$qc = (sc.exe qc $service | Out-String)
if ($qc -notmatch 'DEMAND_START') { throw "the update did not restore the start type of ${service}: $qc" }
$qfailure = (sc.exe qfailure $service | Out-String)
if (($qfailure -split 'RESTART').Count - 1 -lt 3) { throw "the update did not restore the failure actions of ${service}: $qfailure" }
# The record of what to restore is deleted once restored.
$record = Get-ItemProperty -Path "HKLM:\SYSTEM\CurrentControlSet\Services\$service" -Name 'HsmAgentUpdateSuspension' -ErrorAction SilentlyContinue
if ($null -ne $record) { throw "the update left its suspension record under the $service key" }
Assert-StateSecured
Assert-AdminOnly $marker $false

# --- 4. uninstall ---------------------------------------------------------------------------------
Invoke-Agent @('--uninstall')
Wait-State 'absent'
if (Test-Path $installed) { throw "the uninstall left $installed" }
if (Test-Path $config) { throw "the uninstall left $config" }
if (Test-Path (Join-Path $state 'shared')) { throw "the uninstall left the logins (shared)" }
if (-not (Test-Path $marker)) { throw "the uninstall removed the data dir" }
# HsmVector's SID (sc showsid HsmVector): its ACEs are taken back.
$vectorSid = 'S-1-5-80-2248615491-3012399216-2707963910-2726264947-1420143837'
foreach ($path in $data, $marker, (Join-Path $env:ProgramData 'HSM\logs')) {
    $sddl = (Get-Acl -LiteralPath $path).GetSecurityDescriptorSddlForm('Access')
    if ($sddl.Contains($vectorSid)) { throw "the uninstall left HsmVector's ACE on ${path}: $sddl" }
}

Remove-Item -LiteralPath $state -Recurse -Force
Write-Host "Vector service install / start / update / uninstall smoke ok"
