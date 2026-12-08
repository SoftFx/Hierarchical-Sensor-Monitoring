#Requires -Version 5.1
<#
.SYNOPSIS
Runs hsm-agent.exe --update on this machine by hand and checks what it leaves behind.

.DESCRIPTION
The stop / swap / start / health gate / rollback path of --update works on the real HSMAgent service,
so it has no automated test. This script runs the command the way an administrator does, from an
elevated PowerShell, and checks the machine afterwards.

The machine: an agent installed with install-hsmagent-service.cmd, its HSMAgent service, and a
config that points at the test server. The installed exe is the binary the service is registered
with, wherever the agent is installed. Agents older than 0.6.8 have no --update: install the build
under test first.

The server: a test server, one that no other agent uses (agents up to 0.6.6 update themselves from
their server). GET /api/agent/version and GET /api/agent/exe answer from files of its
wwwroot/agent/, read at every request, so changing them needs no restart:
  hsm-agent.exe      what --update installs
  hsm-agent.exe.sig  its release signature (#2117): --update installs nothing without one made with
                     the key the installed agent trusts, which its --version names. The server names
                     it in GET /api/agent/version.
  version.txt        the version it is announced as (x.y.z), one line
A build from source trusts the test key. To sign a file with it, from the root of a copy of the
repository (it makes <file>.sig):
  bash keys/sign-release.sh -k keys/test/hsm-release-test.pem <file> keys/test/hsm-release-test.pub.pem

  Update:    the build under test as hsm-agent.exe, with its .sig, and a version.txt newer than the
             installed agent's version. It need not be the binary's own: with 99.0.0 the scenario can
             be run again, e.g. with the service stopped.
  Rollback:  any program that is no service, e.g. whoami.exe from System32, as hsm-agent.exe, signed
             the same way, and a version.txt newer still. The service starts and stops at once: the
             health gate sees it and --update puts the previous binary back and starts it.
  Unsigned:  as Update, but with no hsm-agent.exe.sig on the server. --update refuses: exit 1, and
             the service is not even stopped for it.

The service may be running or stopped before any scenario: it must be the same afterwards.

.EXAMPLE
.\agent-update-smoke.ps1 -Scenario Update -NewExe C:\stage\hsm-agent.exe -SignatureFile C:\stage\hsm-agent.exe.sig

.EXAMPLE
.\agent-update-smoke.ps1 -Scenario Rollback

.EXAMPLE
.\agent-update-smoke.ps1 -Scenario Unsigned -NewExe C:\stage\hsm-agent.exe

.EXAMPLE
Stop-Service HSMAgent; .\agent-update-smoke.ps1 -Scenario Update -NewExe C:\stage\hsm-agent.exe -SignatureFile C:\stage\hsm-agent.exe.sig

.NOTES
The script changes nothing itself but through hsm-agent.exe --update. A check that fails is reported,
not repaired: the console output of the command says what the machine is left like, and so does the
Application Event Log (source HSMAgent).
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidateSet('Update', 'Rollback', 'Unsigned')]
    [string] $Scenario,

    # The file staged on the server as wwwroot/agent/hsm-agent.exe. Given, the installed binary must
    # be byte-identical to it after the Update scenario.
    [string] $NewExe,

    # The release signature of -NewExe (#2117), staged on the server as wwwroot/agent/hsm-agent.exe.sig
    # beside it: what the Update and the Rollback scenario need. It is checked to be a file that is not
    # empty; --update verifies it. The Unsigned scenario stages none, so it takes no -SignatureFile.
    [string] $SignatureFile,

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

if ($versionBefore -notmatch '(\d+\.\d+\.\d+)' -or [version] $Matches[1] -lt [version] '0.6.8') {
    Stop-Script "The installed agent is ${versionBefore}: agents older than 0.6.8 have no --update. Install the build under test with its install-hsmagent-service.cmd first."
}

if ($SignatureFile) {
    if (-not (Test-Path -LiteralPath $SignatureFile -PathType Leaf)) {
        Stop-Script "-SignatureFile: $SignatureFile is not a file."
    }
    if ((Get-Item -LiteralPath $SignatureFile).Length -eq 0) {
        Stop-Script "-SignatureFile: $SignatureFile is empty."
    }
    if ($Scenario -eq 'Unsigned') {
        Stop-Script "The $Scenario scenario stages no signature the installed agent trusts: do not give -SignatureFile."
    }
} elseif ($Scenario -ne 'Unsigned') {
    # Said here, where it can still be set right, and not by a failed check after the command ran.
    Write-Warning "No -SignatureFile: the $Scenario scenario installs only through a release signature. The server's wwwroot/agent/ must carry hsm-agent.exe.sig next to its hsm-agent.exe, made with the key the installed agent trusts, or --update refuses with exit 1."
}

# A refused download leaves no file to look at, so what was there before is known: hsm-agent.old.exe
# may be one an earlier Update scenario left (it stays until the next start of the service).
$oldBefore = Test-Path -LiteralPath $previousExe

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
    if ($SignatureFile) {
        Write-Host "             signed by $SignatureFile, staged on the server as hsm-agent.exe.sig"
    } elseif ($Scenario -eq 'Unsigned') {
        Write-Host "             with no hsm-agent.exe.sig on the server"
    }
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

$exitExpected = if ($Scenario -eq 'Update') { 0 } elseif ($Scenario -eq 'Rollback') { 2 } else { 1 }
Confirm-That "the exit code is $exitExpected" ($run.ExitCode -eq $exitExpected) "it is $($run.ExitCode)"

if ($Scenario -eq 'Update') {
    Confirm-That 'the log says the release signature was verified, with the key of the installed agent' `
        ($run.Output -match 'release signature verified \(key [0-9a-f]{64}\)') "it does not: $($run.Output)"
}
if ($Scenario -eq 'Unsigned') {
    Confirm-That 'what it says is the release signature, and that nothing is changed' `
        ($run.Output -match 'release signature' -and $run.Output -match 'nothing is changed') "it says: $($run.Output)"
}

# The service runs as SYSTEM and the command as the administrator who ran this script. A process
# it could not open to wait for its exit is said in its output; a start that finds that process
# still there then fails the health gate.
Confirm-That "nothing says the command could not wait for the service's process to exit" ($run.Output -notmatch 'cannot wait for the') 'the output of --update says it could not'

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
if ($Scenario -eq 'Unsigned' -and $stateBefore -eq 'Running') {
    # A refused download is refused before the stop: the process of the service is the one from before.
    $processAfter = (Get-CimInstance Win32_Service -Filter "Name='$serviceName'").ProcessId
    Confirm-That "the service still runs as the process from before ($($registration.ProcessId)): it was not stopped" `
        ($processAfter -eq $registration.ProcessId -and $processAfter -ne 0) "it runs as $processAfter now"
}

if ($Scenario -eq 'Update') {
    Confirm-That 'hsm-agent.new.exe is gone' (-not (Test-Path -LiteralPath $stagedExe)) 'it is still there'
    if (Test-Path -LiteralPath $previousExe) {
        Write-Host "  note  hsm-agent.old.exe stays until the next start of the service: the --update process still runs under it when the new version starts" -ForegroundColor DarkGray
    }
} elseif ($Scenario -eq 'Rollback') {
    Confirm-That 'hsm-agent.old.exe is gone: it was put back as hsm-agent.exe' (-not (Test-Path -LiteralPath $previousExe)) 'it is still there'
    Confirm-That 'hsm-agent.new.exe (the refused binary) is gone: it was removed with the rollback' (-not (Test-Path -LiteralPath $stagedExe)) 'it is still there'
    if ($stateBefore -eq 'Stopped') {
        Write-Host "  note  look at the service again a minute later (sc query $serviceName): the refused version died, and the SCM's recovery may restart the service then (sc qfailure $serviceName lists its actions)" -ForegroundColor DarkGray
    }
} else {
    $oldNow = Test-Path -LiteralPath $previousExe
    Confirm-That 'hsm-agent.old.exe is as it was before: nothing was swapped' ($oldNow -eq $oldBefore) $(if ($oldBefore) { 'it is gone now' } else { 'it is there now' })
    Confirm-That 'hsm-agent.new.exe is gone: the refused download is not left behind' (-not (Test-Path -LiteralPath $stagedExe)) 'it is still there'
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
