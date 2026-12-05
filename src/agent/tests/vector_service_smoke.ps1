# The agent's Vector as a real Windows service (product logs, #2040, part W1). CI only: it registers,
# starts, updates and removes the service HsmVector, so it needs an elevated, disposable machine (the
# GitHub windows runner). agent-windows-build.yml and agent-release.yml run it after the agent's own
# service smoke. Never run it on a machine whose services matter.
#
#   pwsh src/agent/tests/vector_service_smoke.ps1 -Exe <built hsm-agent.exe> -Vector <fetch-vector.ps1 output>
#
# Checks, in order:
#   1. --install --vector-from: Vector copied beside the exe, HsmVector registered as LocalSystem, manual
#      start, `--config-dir ... --watch-config --threads 2`, restart on failure, NOT started; the state
#      dir %ProgramData%\HSM\vector is SYSTEM + Administrators only.
#   2. With a minimal configuration in the config dir, the service starts and stays running: the
#      official zip runs as a service under our registration (ADR-0026 point 18, "not yet run").
#   3. --install --vector-from again (an agent upgrade): the running service is stopped, the binary
#      replaced and the service running again; the data dir keeps what Vector wrote.
#   4. --uninstall: no HsmVector, no Vector beside the exe, no config dir; the data dir stays.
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
if ($qc -notmatch 'LocalSystem') { throw "$service must run as LocalSystem" }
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

$wide = 'BUILTIN\\Users|\bEveryone\b|Authenticated Users|S-1-5-32-545(?!\d)|S-1-1-0(?!\d)|S-1-5-11(?!\d)'
$acl = (icacls $state | Out-String)
Write-Host $acl
if ($acl -match $wide) { throw "$state grants a wide principal ($($Matches[0])); the store logins will live there" }
if ($acl -match '\(I\)') { throw "$state still inherits ACEs" }
if (-not (Test-Path $config) -or -not (Test-Path $data)) { throw "config and data dirs were not created" }

# --- 2. start under our registration --------------------------------------------------------------
$base = @{
    data_dir = $data
    sources  = @{ smoke_internal = @{ type = 'internal_metrics' } }
    sinks    = @{ smoke_out = @{ type = 'blackhole'; inputs = @('smoke_internal') } }
} | ConvertTo-Json -Depth 5
[IO.File]::WriteAllText((Join-Path $config '00-smoke.json'), $base)
Start-Service -Name $service
Wait-State 'Running'
Start-Sleep -Seconds 5
if ((Get-State) -ne 'Running') {
    Get-WinEvent -LogName System -MaxEvents 10 | Format-List TimeCreated, ProviderName, Message | Out-String | Write-Host
    throw "$service stopped by itself"
}
$marker = Join-Path $data 'smoke-marker.txt'
Set-Content -Path $marker -Value 'kept across the update and the uninstall'

# --- 3. update ------------------------------------------------------------------------------------
Invoke-Agent @('--install', '--vector-from', $Vector)
Wait-State 'Running'
if (-not (Test-Path $marker)) { throw "the update lost the data dir" }

# --- 4. uninstall ---------------------------------------------------------------------------------
Invoke-Agent @('--uninstall')
Wait-State 'absent'
if (Test-Path $installed) { throw "the uninstall left $installed" }
if (Test-Path $config) { throw "the uninstall left $config" }
if (-not (Test-Path $marker)) { throw "the uninstall removed the data dir" }

Remove-Item -LiteralPath $state -Recurse -Force
Write-Host "Vector service install / start / update / uninstall smoke ok"
