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
#      `--config-dir ... --watch-config --threads 2`, restart on failure, NOT started;
#      %ProgramData%\HSM and the state dir %ProgramData%\HSM\vector are owned by Administrators with a
#      protected DACL of SYSTEM + Administrators only; config and data add HsmVector (read, modify);
#      HSM\logs and HSM\logs-policy.json are there (tests/product_logs_smoke.ps1 checks every ACE).
#   2. With a minimal configuration in the config dir, the service starts and stays running: the
#      official zip runs as a service under our registration (ADR-0026 point 18, "not yet run").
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
$expectedPath = '"' + (Join-Path $installed 'bin\vector.exe') + '" --config-dir "' + $config + '" --watch-config --threads 2'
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
    $acl = (icacls $state | Out-String)
    if ($acl -match 'HsmVector') { throw "the state dir itself must give HsmVector nothing: $acl" }
    if (-not (Test-Path (Join-Path $env:ProgramData 'HSM\logs') -PathType Container)) { throw "HSM\logs was not created" }
    if (-not (Test-Path (Join-Path $env:ProgramData 'HSM\logs-policy.json') -PathType Leaf)) { throw "HSM\logs-policy.json was not written" }
}
Assert-StateSecured

# --- 2. start under our registration --------------------------------------------------------------
$base = @{
    data_dir = $data
    sources  = @{ smoke_internal = @{ type = 'internal_metrics' } }
    sinks    = @{ smoke_out = @{ type = 'blackhole'; inputs = @('smoke_internal') } }
} | ConvertTo-Json -Depth 5
[IO.File]::WriteAllText((Join-Path $config '00-smoke.json'), $base)

# Why HsmVector did not start. Vector in service mode drops the error of its start-up silently
# (vector_windows.rs: a failed prepare_start returns without a status, so the SCM sees 1067), so:
# its configuration, the ACLs on the way to what it reads and writes, the SCM's events, Vector's own
# console output as NT SERVICE\HsmVector, and one start per suspect with that suspect removed.
function Show-StartDiagnostics() {
    Write-Host '--- diagnostics: HsmVector did not start ---'
    foreach ($q in 'qc', 'qprivs', 'qsidtype', 'queryex') { sc.exe $q $service | Out-String | Write-Host }
    $paths = @()
    $p = Join-Path $installed 'bin\vector.exe'
    while ($p) { $paths += $p; $p = Split-Path -Parent $p }
    $paths += @($state, $config, (Join-Path $config '00-smoke.json'), $data)
    foreach ($path in $paths) { icacls $path 2>&1 | Out-String | Write-Host }
    Get-WinEvent -FilterHashtable @{ LogName = 'System'; Id = 7000, 7009, 7023, 7024, 7034, 7038, 7041; StartTime = (Get-Date).AddMinutes(-15) } -ErrorAction SilentlyContinue |
        Where-Object { $_.Message -match 'HSM Log Shipper|HsmVector' } | Format-List TimeCreated, Id, Message | Out-String | Write-Host

    $exe = Join-Path $installed 'bin\vector.exe'
    $original = "`"$exe`" --config-dir `"$config`" --watch-config --threads 2"
    $account = "NT SERVICE\$service"
    function Try-Start([string] $label) {
        try {
            Start-Service -Name $service -ErrorAction Stop
            Start-Sleep -Seconds 5
            Write-Host "EXPERIMENT ${label}: $(Get-State)"
        }
        catch { Write-Host "EXPERIMENT ${label}: does not start ($($_.Exception.Message)); $((sc.exe queryex $service | Select-String 'WIN32_EXIT_CODE') -join '')" }
        Stop-Service -Name $service -Force -ErrorAction SilentlyContinue
        Get-Process -Name vector -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
        Start-Sleep -Seconds 2
    }

    # Vector's console output as the account: the first vector.exe takes the SCM's control pipe (and
    # waits there), so the second one cannot and falls back to the console, printing what fails.
    $first = Join-Path $data 'vector-first.log'
    $console = Join-Path $data 'vector-console.log'
    $cmd = "`"$env:SystemRoot\System32\cmd.exe`""
    $wrapped = "$cmd /c `"start `"`" /b `"$exe`" --version > `"$first`" 2>&1 & ping -n 4 127.0.0.1 > nul & `"$exe`" --config-dir `"$config`" --watch-config --threads 2 > `"$console`" 2>&1`""
    sc.exe config $service binPath= $wrapped | Out-Null
    sc.exe start $service | Out-Null
    Start-Sleep -Seconds 20
    foreach ($log in $first, $console) {
        Write-Host "--- $log ---"
        if (Test-Path $log) { Get-Content -LiteralPath $log -Raw | Write-Host } else { Write-Host '(none)' }
    }
    $wrapper = (Get-CimInstance Win32_Service -Filter "Name='$service'").ProcessId
    if ($wrapper) { Stop-Process -Id $wrapper -Force -ErrorAction SilentlyContinue }
    Get-Process -Name vector -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 3

    sc.exe config $service binPath= "`"$exe`" --config-dir `"$config`" --threads 2" | Out-Null
    Try-Start 'without --watch-config'
    sc.exe config $service binPath= $original | Out-Null

    # Which right on the state dir itself (this folder only, nothing inherited) Vector needs.
    foreach ($rights in '(OI)(CI)M', '(X)', '(RA)', '(RD)', '(RD,RA)', '(RX)', '(AD)', '(WD)') {
        icacls $state /grant "${account}:$rights" | Out-Null
        Try-Start "with $rights on the state dir"
        icacls $state /remove:g $account | Out-Null
    }

    sc.exe privs $service 'SeChangeNotifyPrivilege/SeCreateGlobalPrivilege/SeImpersonatePrivilege/SeIncreaseWorkingSetPrivilege' | Out-Null
    Try-Start 'with SeChangeNotify, SeCreateGlobal, SeImpersonate, SeIncreaseWorkingSet'
    sc.exe privs $service 'SeChangeNotifyPrivilege' | Out-Null

    sc.exe config $service obj= LocalSystem | Out-Null
    Try-Start 'as LocalSystem'
}

try {
    Start-Service -Name $service
    Wait-State 'Running'
    Start-Sleep -Seconds 5
    if ((Get-State) -ne 'Running') { throw "$service stopped by itself" }
}
catch {
    $failure = $_.Exception.Message
    Show-StartDiagnostics
    throw "$service did not run as NT SERVICE\HsmVector: $failure"
}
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
