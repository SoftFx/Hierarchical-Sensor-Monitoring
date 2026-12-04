#Requires -Version 5.1
<#
.SYNOPSIS
Runs hsm-agent.exe --update on this machine by hand and checks what it leaves behind.

.DESCRIPTION
The stop / swap / start / health gate / rollback path of --update works on the real HSMAgent service,
so it has no automated test. This script runs the command the way an administrator does, from an
elevated PowerShell, and checks the machine afterwards.

The machine: an agent installed with install-hsmagent-service.cmd, the HSMAgent service registered
with %ProgramFiles%\HSM Agent\hsm-agent.exe, and a config that points at the test server. Agents
older than 0.6.7 have no --update: install the build under test first.

The server: a test server, one that no other agent uses (agents up to 0.6.6 update themselves from
their server). GET /api/agent/version and GET /api/agent/exe answer from two files of its
wwwroot/agent/, read at every request, so changing them needs no restart:
  hsm-agent.exe  what --update installs
  version.txt    the version it is announced as (x.y.z), one line
  Update:    the build under test as hsm-agent.exe, and a version.txt newer than the installed
             agent's version. It need not be the binary's own: with 99.0.0 the scenario can be run
             again, e.g. with the service stopped.
  Rollback:  any program that is no service, e.g. whoami.exe from System32, as hsm-agent.exe, and a
             version.txt newer still. The service starts and is gone at once: the health gate fails
             after its 30 s and --update puts the previous binary back.

The service may be running or stopped before either scenario: it must be the same afterwards.

.EXAMPLE
.\agent-update-smoke.ps1 -Scenario Update -NewExe C:\stage\hsm-agent.exe

.EXAMPLE
.\agent-update-smoke.ps1 -Scenario Rollback

.EXAMPLE
Stop-Service HSMAgent; .\agent-update-smoke.ps1 -Scenario Update -NewExe C:\stage\hsm-agent.exe

.NOTES
The script changes nothing itself but through hsm-agent.exe --update. A check that fails is reported,
not repaired: the console output of the command says what the machine is left like, and so does the
Application Event Log (source HSMAgent).
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidateSet('Update', 'Rollback')]
    [string] $Scenario,

    # The file staged on the server as wwwroot/agent/hsm-agent.exe. Given, the installed binary must
    # be byte-identical to it after the Update scenario.
    [string] $NewExe,

    # Pass --allow-untrusted: the server's certificate is not trusted, and the config allows that.
    [switch] $AllowUntrusted,

    # The config the commands read (--config). The agent's own one when omitted.
    [string] $Config
)

$ErrorActionPreference = 'Stop'

$serviceName = 'HSMAgent'
$failures = [System.Collections.Generic.List[string]]::new()

function Stop-Script([string] $Message) {
    Write-Host $Message -ForegroundColor Red
    exit 1
}

function Confirm-That([string] $What, [bool] $Holds, [string] $Unless) {
    if ($Holds) {
        Write-Host "  ok    $What" -ForegroundColor Green
    } else {
        Write-Host "  FAIL  ${What}: $Unless" -ForegroundColor Red
        $script:failures.Add($What)
    }
}

# The exe's exit code and what it printed on both streams. The output goes to files: a native
# command's stderr is an error record in Windows PowerShell, and would stop the script.
function Invoke-Agent([string] $Exe, [string[]] $Arguments) {
    $out = [IO.Path]::GetTempFileName()
    $err = [IO.Path]::GetTempFileName()
    try {
        $process = Start-Process -FilePath $Exe -ArgumentList $Arguments -NoNewWindow -PassThru `
            -RedirectStandardOutput $out -RedirectStandardError $err
        $null = $process.Handle # read while it runs, for the exit code to be there once it ended
        if (-not $process.WaitForExit(300000)) {
            throw "$Exe did not exit within 5 minutes and is not killed: look at the Event Log (source HSMAgent)"
        }
        # The agent prints UTF-8 on stdout; what it prints on stderr is left to the shell's reading.
        $printed = @(Get-Content -LiteralPath $out -Raw -Encoding UTF8) + @(Get-Content -LiteralPath $err -Raw)
        [pscustomobject]@{
            ExitCode = $process.ExitCode
            Output   = ($printed -join "`n").Trim()
        }
    } finally {
        Remove-Item -LiteralPath $out, $err -Force -ErrorAction SilentlyContinue
    }
}

function Get-Sha256([string] $Path) {
    (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
}

# --- The machine -----------------------------------------------------------------------------------

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Stop-Script "Run this from an elevated PowerShell: hsm-agent --update needs the Administrator role."
}

$registration = Get-CimInstance Win32_Service -Filter "Name='$serviceName'"
if (-not $registration) {
    Stop-Script "The $serviceName service is not installed on this machine: install the build under test with install-hsmagent-service.cmd first."
}
# What --install registers: the exe in quotes. Anything else is taken as the path, and has to be a file.
$installExe = if ($registration.PathName -match '^"([^"]+)"') { $Matches[1] } else { $registration.PathName.Trim() }
if (-not (Test-Path -LiteralPath $installExe -PathType Leaf)) {
    Stop-Script "The $serviceName service is registered with $installExe, which is not a file."
}
$installDir = Split-Path -Parent $installExe
$stagedExe = Join-Path $installDir 'hsm-agent.new.exe'
$previousExe = Join-Path $installDir 'hsm-agent.old.exe'

$stateBefore = (Get-Service -Name $serviceName).Status.ToString()
if ($stateBefore -ne 'Running' -and $stateBefore -ne 'Stopped') {
    Stop-Script "The $serviceName service is ${stateBefore}: wait until it is Running or Stopped."
}

$versionBefore = (& $installExe --version | Out-String).Trim()
$hashBefore = Get-Sha256 $installExe

if ($versionBefore -notmatch '(\d+\.\d+\.\d+)' -or [version] $Matches[1] -lt [version] '0.6.7') {
    Stop-Script "The installed agent is ${versionBefore}: agents older than 0.6.7 have no --update. Install the build under test with its install-hsmagent-service.cmd first."
}

if ($NewExe) {
    if (-not (Test-Path -LiteralPath $NewExe -PathType Leaf)) {
        Stop-Script "-NewExe: $NewExe is not a file."
    }
    $versionStaged = (& $NewExe --version | Out-String).Trim()
    $hashStaged = Get-Sha256 $NewExe
}

Write-Host "Scenario $Scenario. The $serviceName service is $stateBefore."
Write-Host "  installed: $installExe"
Write-Host "             $versionBefore, SHA-256 $hashBefore"
if ($NewExe) {
    Write-Host "  staged:    $NewExe"
    Write-Host "             $versionStaged, SHA-256 $hashStaged"
}

$common = @()
if ($Config) {
    $common += "--config `"$Config`""
}

# --- What changes nothing --------------------------------------------------------------------------

Write-Host "`nWhat changes nothing"

# The commands compare the version built into the exe that runs them, so they must be the installed one.
$copyDir = Join-Path ([IO.Path]::GetTempPath()) "hsm-agent-update-smoke-$PID"
try {
    New-Item -ItemType Directory -Path $copyDir | Out-Null
    $copy = Join-Path $copyDir 'hsm-agent.exe'
    Copy-Item -LiteralPath $installExe -Destination $copy
    $run = Invoke-Agent $copy (@('--check-update') + $common)
    Confirm-That 'a copy of the exe refuses --check-update (exit 1, "run the installed exe")' `
        ($run.ExitCode -eq 1 -and $run.Output -match 'run the installed exe') "exit $($run.ExitCode): $($run.Output)"
} finally {
    Remove-Item -LiteralPath $copyDir -Recurse -Force -ErrorAction SilentlyContinue
}

# A script must never read a typo as an outcome of the update (2 is one).
$run = Invoke-Agent $installExe (@('--update', '--bogus') + $common)
Confirm-That '--update with an unknown argument exits with 1' ($run.ExitCode -eq 1) "exit $($run.ExitCode): $($run.Output)"

# 10: the server offers a newer version. Anything else, there is nothing to run.
$run = Invoke-Agent $installExe (@('--check-update') + $common)
Write-Host "  --check-update: $($run.Output -replace "`n", "`n                  ")"
if ($run.ExitCode -ne 10) {
    Stop-Script "--check-update exited with $($run.ExitCode), not 10: stage the files of the scenario in the server's wwwroot/agent first. Nothing is changed."
}

# --- The update ------------------------------------------------------------------------------------

$update = @('--update') + $common
if ($AllowUntrusted) {
    $update += '--allow-untrusted'
}
Write-Host "`nhsm-agent.exe $($update -join ' ')"
$clock = [Diagnostics.Stopwatch]::StartNew()
$run = Invoke-Agent $installExe $update
$clock.Stop()
Write-Host $run.Output
Write-Host "exit code $($run.ExitCode), $([int] $clock.Elapsed.TotalSeconds) s"

# --- What is left ----------------------------------------------------------------------------------

Write-Host "`nWhat is left"

$exitExpected = if ($Scenario -eq 'Update') { 0 } else { 2 }
Confirm-That "the exit code is $exitExpected" ($run.ExitCode -eq $exitExpected) "it is $($run.ExitCode)"

$versionAfter = $null
$hashAfter = $null
if (Test-Path -LiteralPath $installExe -PathType Leaf) {
    $versionAfter = (& $installExe --version | Out-String).Trim()
    $hashAfter = Get-Sha256 $installExe
}
Confirm-That 'hsm-agent.exe is in place' ($null -ne $hashAfter) 'it is gone'
$whatItIs = if ($null -eq $hashAfter) { 'it is gone' } else { "its SHA-256 is $hashAfter" }

if ($Scenario -eq 'Update') {
    if ($NewExe) {
        Confirm-That 'the installed binary is the one staged on the server' ($hashAfter -eq $hashStaged) "${whatItIs}, the staged one's $hashStaged"
    } else {
        Confirm-That 'the installed binary is not the one from before' ($null -ne $hashAfter -and $hashAfter -ne $hashBefore) 'it is unchanged'
    }
} else {
    Confirm-That 'the installed binary is the one from before' ($null -ne $hashAfter -and $hashAfter -eq $hashBefore) "${whatItIs}, before it was $hashBefore"
    Confirm-That "its version is still the one from before ($versionBefore)" ($versionAfter -eq $versionBefore) $(if ($versionAfter) { "it is $versionAfter" } else { 'it is gone' })
}

# A service that ran before was started again by the command, and may still be starting: it is
# given a minute to be Running.
$service = Get-Service -Name $serviceName
$deadline = (Get-Date).AddSeconds(60)
while ($stateBefore -eq 'Running' -and $service.Status -ne 'Running' -and (Get-Date) -lt $deadline) {
    Start-Sleep -Milliseconds 500
    $service.Refresh()
}
Confirm-That "the service is $stateBefore, as before" ($service.Status.ToString() -eq $stateBefore) "it is $($service.Status)"

if ($Scenario -eq 'Update') {
    Confirm-That 'hsm-agent.new.exe is gone' (-not (Test-Path -LiteralPath $stagedExe)) 'it is still there'
    if (Test-Path -LiteralPath $previousExe) {
        Write-Host "  note  hsm-agent.old.exe stays until the next start of the service: the --update process still runs under it when the new version starts" -ForegroundColor DarkGray
    }
} else {
    Confirm-That 'hsm-agent.old.exe is gone: it was put back as hsm-agent.exe' (-not (Test-Path -LiteralPath $previousExe)) 'it is still there'
    if ($stateBefore -eq 'Running') {
        # The previous version, started again, removes what an update leaves behind.
        $deadline = (Get-Date).AddSeconds(10)
        while ((Test-Path -LiteralPath $stagedExe) -and (Get-Date) -lt $deadline) {
            Start-Sleep -Milliseconds 500
        }
        Confirm-That 'hsm-agent.new.exe (the refused binary) is gone: the service removed it at its start' (-not (Test-Path -LiteralPath $stagedExe)) 'it is still there'
    } elseif (Test-Path -LiteralPath $stagedExe) {
        Write-Host "  note  hsm-agent.new.exe (the refused binary) stays until the next start of the service: nothing was started to remove it" -ForegroundColor DarkGray
        Write-Host "  note  look at the service again a minute later (sc query $serviceName): the refused version died, and the SCM's recovery may restart the service then (sc qfailure $serviceName lists its actions)" -ForegroundColor DarkGray
    }
}

Write-Host ""
Write-Host "  service ${serviceName}: $((Get-Service -Name $serviceName).Status)"
Get-ChildItem -LiteralPath $installDir -Filter 'hsm-agent*' |
    ForEach-Object { Write-Host ("  {0}  {1} bytes" -f $_.Name, $_.Length) }

if ($failures.Count -eq 0) {
    Write-Host "`nPASSED: $Scenario" -ForegroundColor Green
    exit 0
}
Write-Host "`nFAILED: $Scenario ($($failures.Count))" -ForegroundColor Red
Write-Host "  The console output of --update above, and the Application Event Log (source HSMAgent), say what happened."
exit 1
