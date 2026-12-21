# Product logs end to end on a real Windows machine (#2040, part W2 step 7). CI only: it installs the
# agent and its Vector as services from a bundle, trusts a certificate machine-wide and deletes files
# under %ProgramData%\HSM\logs, so it needs an elevated, disposable machine (the GitHub windows
# runner). agent-windows-build.yml and agent-release.yml run it after the other service smokes. It
# refuses to run outside GitHub Actions unless -ThisMachineIsDisposable is given.
#
#   pwsh src/agent/tests/product_logs_e2e_smoke.ps1 -Bundle <agent bundle: hsm-agent.exe, vector\,
#        install-hsmagent-service.cmd, uninstall-hsmagent-service.cmd> -SddlTool <hsm_agent_vector_smoke_tool.exe>
#
# The server and the log store are product_logs_e2e_stub.py (beside this script): HTTPS for the
# agent, which always speaks TLS to its server (the directive, GET /api/agent/log-configuration?
# platform=windows, the sensor values), HTTPS with a basic-auth write login for Vector
# (VictoriaLogs' /insert/jsonline). Its host configuration is the server's Windows golden
# (tests/contracts/product-logs/host-configuration.windows.json) with the sinks pointed at it; see the
# stub for what else differs.
#
# Checks, in order (each failure names what was expected; the diagnostics follow it):
#   1. A W1 install: HsmVector registered as LocalSystem (W1's registration), its state directory
#      with W1's SYSTEM + Administrators DACL. The bundle's install-hsmagent-service.cmd runs as an
#      operator runs it (productLogs.enabled in the bundle's config.json, the policy allowing the
#      stub's store and one unrelated channel, not the computer's own log).
#   2. HsmVector converted in place: NT SERVICE\HsmVector, SeChangeNotifyPrivilege only, an
#      unrestricted SID type (sc qc / qprivs / qsidtype); every folder's owner and DACL exactly as the
#      agent's vector_acl.hpp builds them (from -SddlTool), %ProgramData%\HSM protected SY + BA.
#   3. The agent fetched the configuration (platform windows, its key, X-Agent-Platform), handed it
#      over and applied it (applied.json, the config files), HsmVector automatic and running.
#   4. Files under HSM\logs\smoke-app\main\: every line delivered to the store (module and kind
#      from the path, the golden's product, the tenant and login); Vector's read position reached
#      each file's size (checkpoints.json); a delivered file older than the quiet period (the
#      policy's minRetentionSecs) deleted by the agent with POSIX semantics (its name gone while this
#      script still holds a read handle that shares delete); a file with an open writer kept, and
#      deleted once the writer closes; a delivered file within the quiet period kept.
#      The agent's own log: its folder reported as the module agent of this host, its lines in the
#      store although the policy does not list the folder, and config.json closed to Vector.
#   5. The Product logs sensors posted: Configuration "<version> applied", Vector running true,
#      Sources/src-root ok, and the other paths of the shared table. The computer's own log, which the
#      policy does not allow, says so in its own source's sensor and stops nothing: everything above
#      was read with it refused.
#   5a. The computer's own log, allowed with `hsm-agent.exe --allow-system-log` (the rest of the policy
#      kept, a second run changes nothing): Vector reads both channels as NT SERVICE\HsmVector, with the
#      event's level, channel and provider; no event from before the command; the agent's own provider is
#      left out; an event written while Vector is stopped comes once, and the earlier ones do not repeat.
#   6. A second version with an Event Log source of a product (Application, System) in place of the
#      computer's own log: fetched, applied with
#      Vector running, and an Application event written now is delivered (Vector reads the Event Log
#      as NT SERVICE\HsmVector). Whether Vector reloaded or was restarted is reported.
#   7. uninstall-hsmagent-service.cmd: no HSMAgent, no HsmVector, no Vector beside the exe; HSM\logs,
#      the policy file and the data folder stay; the logs root without HsmVector's ACE; the
#      application's folder and its kept file unchanged (descriptor and content).
#   8. The agent's log from this smoke's install to its uninstall: no [ERROR] line.
param(
    [Parameter(Mandatory = $true)] [string] $Bundle,
    [Parameter(Mandatory = $true)] [string] $SddlTool,
    [string] $Golden = (Join-Path $PSScriptRoot '..\..\..\tests\contracts\product-logs\host-configuration.windows.json'),
    [string] $SystemLogGolden = (Join-Path $PSScriptRoot '..\..\..\tests\contracts\product-logs\host-configuration.windows-system-log.json'),
    [string] $Python = 'python',
    [int] $AgentPort = 47480,
    [int] $SinkPort = 47443,
    [switch] $ThisMachineIsDisposable
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

if ($env:GITHUB_ACTIONS -ne 'true' -and -not $ThisMachineIsDisposable) {
    throw "this smoke installs services and trusts a certificate machine-wide: run it on a disposable machine (GitHub Actions, or -ThisMachineIsDisposable)"
}
$elevated = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $elevated) { throw "this smoke needs an elevated shell" }

$Bundle = (Resolve-Path $Bundle).Path
$SddlTool = (Resolve-Path $SddlTool).Path
$Golden = (Resolve-Path $Golden).Path
$SystemLogGolden = (Resolve-Path $SystemLogGolden).Path
$stubScript = Join-Path $PSScriptRoot 'product_logs_e2e_stub.py'

$programData = [Environment]::GetFolderPath('CommonApplicationData')
$programFiles = [Environment]::GetFolderPath('ProgramFiles')
$installDir = Join-Path $programFiles 'HSM Agent'
$agentData = Join-Path $programData 'HSM Agent'
$root = Join-Path $programData 'HSM'
$state = Join-Path $root 'vector'
$logs = Join-Path $root 'logs'
$policy = Join-Path $root 'logs-policy.json'
$app = Join-Path $logs 'smoke-app'
$appLog = Join-Path $app 'main'
$vectorService = 'HsmVector'
$vectorSid = 'S-1-5-80-2248615491-3012399216-2707963910-2726264947-1420143837'
$accessKey = 'e2e-smoke-access-key'
$agentLog = Join-Path $agentData 'logs\hsm-agent.log'
# The lines already there: an earlier smoke of the same job ran an agent against a dead address, and its log stays.
$agentLogBefore = @(Get-Content -LiteralPath $agentLog -ErrorAction SilentlyContinue).Count
$versions = @{ 1 = 'e2esmoke1'; 2 = 'e2esmoke2' }

$work = Join-Path ($(if ($env:RUNNER_TEMP) { $env:RUNNER_TEMP } else { [IO.Path]::GetTempPath() })) "hsm-product-logs-e2e-$PID"
$out = Join-Path $work 'stub'
New-Item -ItemType Directory -Force -Path $work, $out | Out-Null

function Step([string] $text) { Write-Host "--- $text" }
function Ok([string] $text) { Write-Host "ok: $text" }

function Wait-Until([string] $what, [int] $seconds, [scriptblock] $condition) {
    $deadline = (Get-Date).AddSeconds($seconds)
    while ($true) {
        $value = & $condition
        if ($value) { return $value }
        if ((Get-Date) -gt $deadline) { throw "timed out after $seconds s waiting for: $what" }
        Start-Sleep -Seconds 1
    }
}

function Read-Jsonl([string] $name) {
    $path = Join-Path $out $name
    if (-not (Test-Path -LiteralPath $path)) { return @() }
    # The stub appends while this reads: shared for writing, so neither side's open fails; a torn
    # last line is skipped and read on the next poll.
    $stream = [IO.FileStream]::new($path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]'ReadWrite, Delete')
    try { $text = [IO.StreamReader]::new($stream).ReadToEnd() } finally { $stream.Dispose() }
    $items = foreach ($line in ($text -split "`n")) {
        if (-not $line.Trim()) { continue }
        try { $line | ConvertFrom-Json } catch { }
    }
    return @($items)
}

function Get-ServiceState([string] $name) {
    $service = Get-Service -Name $name -ErrorAction SilentlyContinue
    if ($null -eq $service) { return 'absent' }
    return $service.Status.ToString()
}

function Invoke-Script([string] $script) {
    # As an operator runs it, but with stdin empty, so its `pause` returns at once.
    $stdin = Join-Path $work 'empty-stdin.txt'
    Set-Content -LiteralPath $stdin -Value '' -NoNewline
    $log = Join-Path $work ((Split-Path -Leaf $script) + '.log')
    $p = Start-Process -FilePath 'cmd.exe' -ArgumentList @('/c', "`"$script`"") -WorkingDirectory (Split-Path -Parent $script) `
        -RedirectStandardInput $stdin -RedirectStandardOutput $log -RedirectStandardError "$log.err" -NoNewWindow -PassThru -Wait
    Get-Content -LiteralPath $log, "$log.err" -ErrorAction SilentlyContinue | ForEach-Object { Write-Host "  | $_" }
    return $p.ExitCode
}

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

function Assert-Descriptor([string] $path, [string] $which) {
    $text = (& $SddlTool sddl $which $vectorService | Out-String).Trim()
    if ($LASTEXITCODE -ne 0) { throw "the SDDL tool failed for '$which'" }
    $expected = ([Security.AccessControl.RawSecurityDescriptor]::new($text)).GetSddlForm('Owner, Access')
    $actual = (Get-Acl -LiteralPath $path).GetSecurityDescriptorSddlForm('Owner, Access')
    if ((Get-CanonicalSddl $actual) -ne (Get-CanonicalSddl $expected)) { throw "$path has the descriptor $actual, the agent's vector_acl.hpp builds $expected ($which)" }
    Ok "$path is $which ($actual)"
}

function Get-AgentLog() {
    # What this smoke's own agent logged.
    return @(Get-Content -LiteralPath $agentLog -ErrorAction SilentlyContinue | Select-Object -Skip $agentLogBefore)
}

function Select-ErrorLines([string[]] $lines) {
    # None is let through: the stub answers everything the agent asks from before its start until after its uninstall,
    # and the ERROR event the smoke writes goes to the Application log. A line this smoke ever has to provoke is
    # excluded here, by its exact text and with the reason.
    return @($lines | Where-Object { $_ -match '^\d{4}-\d\d-\d\d \d\d:\d\d:\d\d \[ERROR\] ' })
}

function Assert-AgentLog([string[]] $lines) {
    # Without its first line this is not the agent's log of this run (moved, or rolled over): that must not pass.
    if (-not ($lines -match "HSM Agent starting: streaming to https://127\.0\.0\.1:$AgentPort")) { throw "$agentLog has no start of this smoke's agent in its $($lines.Count) new lines" }
    $errors = @(Select-ErrorLines $lines)
    if ($errors.Count -gt 0) { throw "the agent logged $($errors.Count) [ERROR] line(s):`n$($errors -join "`n")" }
    Ok "no [ERROR] among the $($lines.Count) lines the agent logged"
}

function Get-AppliedVersion() {
    # Replaced atomically by the agent: a read that meets the replace is retried by the caller.
    try { return ([IO.File]::ReadAllText((Join-Path $state 'applied.json')) | ConvertFrom-Json).version } catch { return $null }
}

function Get-Checkpoints() {
    $positions = @()
    foreach ($file in Get-ChildItem -LiteralPath (Join-Path $state 'data') -Recurse -Filter 'checkpoints.json' -File -ErrorAction SilentlyContinue) {
        try {
            $json = [IO.File]::ReadAllText($file.FullName) | ConvertFrom-Json
            $positions += @($json.checkpoints | ForEach-Object { [int64] $_.position })
        }
        catch { }
    }
    return $positions
}

function New-StoreCertificates([string] $dir) {
    # A CA and a localhost server certificate it signs, as a real store has (a self-signed CA
    # certificate used as the server's is refused by some TLS stacks). Writes store-cert.pem (the
    # server certificate, then the CA) and store-key.pem; returns the CA, without its key, to trust.
    $sha256 = [Security.Cryptography.HashAlgorithmName]::SHA256
    $pkcs1 = [Security.Cryptography.RSASignaturePadding]::Pkcs1
    $now = [DateTimeOffset]::UtcNow
    $caKey = [Security.Cryptography.RSA]::Create(2048)
    $caRequest = [Security.Cryptography.X509Certificates.CertificateRequest]::new('CN=HSM product logs e2e smoke CA', $caKey, $sha256, $pkcs1)
    $caRequest.CertificateExtensions.Add([Security.Cryptography.X509Certificates.X509BasicConstraintsExtension]::new($true, $false, 0, $true))
    $caRequest.CertificateExtensions.Add([Security.Cryptography.X509Certificates.X509KeyUsageExtension]::new(
        [Security.Cryptography.X509Certificates.X509KeyUsageFlags]'KeyCertSign, CrlSign', $true))
    $caRequest.CertificateExtensions.Add([Security.Cryptography.X509Certificates.X509SubjectKeyIdentifierExtension]::new($caRequest.PublicKey, $false))
    $caCert = $caRequest.CreateSelfSigned($now.AddHours(-1), $now.AddDays(2))

    $key = [Security.Cryptography.RSA]::Create(2048)
    $request = [Security.Cryptography.X509Certificates.CertificateRequest]::new('CN=localhost', $key, $sha256, $pkcs1)
    $san = [Security.Cryptography.X509Certificates.SubjectAlternativeNameBuilder]::new()
    $san.AddDnsName('localhost')
    $san.AddIpAddress([Net.IPAddress]::Loopback) # the stub's agent server, https://127.0.0.1
    $request.CertificateExtensions.Add($san.Build())
    $request.CertificateExtensions.Add([Security.Cryptography.X509Certificates.X509BasicConstraintsExtension]::new($false, $false, 0, $true))
    $request.CertificateExtensions.Add([Security.Cryptography.X509Certificates.X509KeyUsageExtension]::new(
        [Security.Cryptography.X509Certificates.X509KeyUsageFlags]'DigitalSignature, KeyEncipherment', $true))
    $usages = [Security.Cryptography.OidCollection]::new()
    $usages.Add([Security.Cryptography.Oid]::new('1.3.6.1.5.5.7.3.1')) | Out-Null # server authentication
    $request.CertificateExtensions.Add([Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension]::new($usages, $false))
    $request.CertificateExtensions.Add([Security.Cryptography.X509Certificates.X509AuthorityKeyIdentifierExtension]::CreateFromCertificate($caCert, $true, $false))
    $serial = [byte[]]::new(16)
    [Security.Cryptography.RandomNumberGenerator]::Fill($serial)
    $serial[0] = $serial[0] -band 0x7f
    $cert = $request.Create($caCert, $now.AddHours(-1), $now.AddDays(1), $serial)

    [IO.File]::WriteAllText((Join-Path $dir 'store-cert.pem'), $cert.ExportCertificatePem() + "`n" + $caCert.ExportCertificatePem() + "`n")
    [IO.File]::WriteAllText((Join-Path $dir 'store-key.pem'), $key.ExportPkcs8PrivateKeyPem() + "`n")
    [IO.File]::WriteAllText((Join-Path $dir 'store-ca.pem'), $caCert.ExportCertificatePem() + "`n")
    return [Security.Cryptography.X509Certificates.X509Certificate2]::new($caCert.RawData)
}

function Write-LogFile([string] $path, [string[]] $lines, [bool] $old) {
    # LF line ends; each first line long enough for Vector's fingerprint and unique.
    [IO.File]::WriteAllText($path, (($lines | ForEach-Object { $_ + ' ' + ('.' * 200) }) -join "`n") + "`n")
    if ($old) { [IO.File]::SetLastWriteTimeUtc($path, [DateTime]::UtcNow.AddDays(-3)) }
    return (Get-Item -LiteralPath $path).Length
}

$stub = $null
$certThumbprint = $null
$reader = $null
$writer = $null
$failed = $true

function Show-Diagnostics() {
    Write-Host '=============== diagnostics ==============='
    foreach ($name in 'HSMAgent', $vectorService) {
        foreach ($q in 'qc', 'queryex', 'qprivs', 'qsidtype') { sc.exe $q $name 2>&1 | Out-String | Write-Host }
    }
    Write-Host "--- [ERROR] lines of this smoke's agent"
    Select-ErrorLines (Get-AgentLog) | Write-Host
    if (Test-Path -LiteralPath $agentLog) {
        Write-Host "--- $agentLog (last 150 lines)"
        Get-Content -LiteralPath $agentLog -Tail 150 | Write-Host
    }
    foreach ($name in 'fetches.jsonl', 'agent-refused.jsonl', 'sink-refused.jsonl') {
        Write-Host "--- stub $name"; Read-Jsonl $name | ForEach-Object { $_ | ConvertTo-Json -Compress -Depth 4 | Write-Host }
    }
    Write-Host '--- stub requests (last 40)'
    Read-Jsonl 'requests.jsonl' | Select-Object -Last 40 | ForEach-Object { Write-Host $_.request }
    Write-Host '--- stub sink lines (last 10)'
    Read-Jsonl 'sink.jsonl' | Select-Object -Last 10 | ForEach-Object { $_ | ConvertTo-Json -Compress -Depth 4 | Write-Host }
    Write-Host '--- Product logs sensor values (last 20)'
    Read-Jsonl 'sensors.jsonl' | Select-Object -Last 20 | ForEach-Object { "$($_.Path) = $($_.Value) [$($_.Comment)]" | Write-Host }
    Get-Content -LiteralPath (Join-Path $work 'stub.err') -Tail 30 -ErrorAction SilentlyContinue | Write-Host
    if (Test-Path -LiteralPath $state) {
        Write-Host "--- $state"
        Get-ChildItem -LiteralPath $state -Recurse -Force -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -notmatch '\\(shared|handover|staging)\\' } |
            ForEach-Object { "{0,10} {1}" -f $(if ($_.PSIsContainer) { '<dir>' } else { $_.Length }), $_.FullName } | Write-Host
        $applied = Join-Path $state 'applied.json'
        if (Test-Path -LiteralPath $applied) { Write-Host "applied.json: $(Get-Content -Raw -LiteralPath $applied)" }
        $metrics = Get-ChildItem -LiteralPath (Join-Path $state 'metrics') -Filter 'metrics-*.json' -ErrorAction SilentlyContinue | Sort-Object Name | Select-Object -Last 1
        if ($metrics) {
            Write-Host "--- Vector's internal metrics, errors and sends ($($metrics.Name))"
            Get-Content -LiteralPath $metrics.FullName -Tail 400 | Where-Object { $_ -match 'error|discarded|reloaded|sent_events|http_client' } |
                Select-Object -Last 40 | Write-Host
        }
    }
    if (Test-Path -LiteralPath $logs) {
        Write-Host "--- $logs"
        Get-ChildItem -LiteralPath $logs -Recurse -Force -ErrorAction SilentlyContinue |
            ForEach-Object { "{0,10} {1} {2}" -f $(if ($_.PSIsContainer) { '<dir>' } else { $_.Length }), $_.LastWriteTimeUtc.ToString('o'), $_.FullName } | Write-Host
    }
    Get-WinEvent -FilterHashtable @{ LogName = 'System'; ProviderName = 'Service Control Manager'; StartTime = (Get-Date).AddMinutes(-30) } -ErrorAction SilentlyContinue |
        Where-Object { $_.Message -match 'HSM|Vector' } | Select-Object -First 20 | Format-List TimeCreated, Id, Message | Out-String | Write-Host
    Write-Host '==========================================='
}

try {
    # --- 0. preconditions, the store's certificate, the stub ---------------------------------------
    Step 'preconditions'
    foreach ($name in 'HSMAgent', $vectorService) {
        if ((Get-ServiceState $name) -ne 'absent') { throw "setup: the service $name already exists on this machine" }
    }
    if (Test-Path -LiteralPath $installDir) { throw "setup: $installDir already exists on this machine" }
    # An earlier smoke of the same job leaves the agent's data dir with its own config.json, which the
    # install script would keep.
    $leftover = Join-Path $agentData 'config.json'
    if (Test-Path -LiteralPath $leftover) {
        Write-Host "removing $leftover, left by an earlier smoke of this job"
        Remove-Item -LiteralPath $leftover -Force
    }
    foreach ($needed in 'hsm-agent.exe', 'vector\bin\vector.exe', 'install-hsmagent-service.cmd', 'uninstall-hsmagent-service.cmd') {
        if (-not (Test-Path -LiteralPath (Join-Path $Bundle $needed))) { throw "setup: the bundle $Bundle has no $needed" }
    }

    Step 'the store certificate (localhost), its CA trusted machine-wide'
    $ca = New-StoreCertificates $work
    # Vector for Windows trusts the system's root store (schannel), as it would trust a store's real
    # certificate; nothing in the host configuration may carry TLS settings.
    $rootStore = [Security.Cryptography.X509Certificates.X509Store]::new('Root', 'LocalMachine')
    $rootStore.Open('ReadWrite')
    $rootStore.Add($ca)
    $rootStore.Close()
    $certThumbprint = $ca.Thumbprint
    $certPem = Join-Path $work 'store-cert.pem'
    $keyPem = Join-Path $work 'store-key.pem'
    Ok "CA $certThumbprint in LocalMachine\Root"

    Step 'the stub server and store'
    $stub = Start-Process -FilePath $Python -ArgumentList @("`"$stubScript`"", '--golden', "`"$Golden`"",
        '--system-log-golden', "`"$SystemLogGolden`"", '--agent-port', $AgentPort,
        '--sink-port', $SinkPort, '--cert', "`"$certPem`"", '--key', "`"$keyPem`"", '--access-key', $accessKey, '--out', "`"$out`"") `
        -RedirectStandardOutput (Join-Path $work 'stub.out') -RedirectStandardError (Join-Path $work 'stub.err') -NoNewWindow -PassThru
    Wait-Until 'the stub to listen' 30 {
        if ($stub.HasExited) { throw "the stub exited ($($stub.ExitCode)): $(Get-Content -Raw -LiteralPath (Join-Path $work 'stub.err'))" }
        (Get-Content -LiteralPath (Join-Path $work 'stub.out') -ErrorAction SilentlyContinue) -match 'stub ready'
    } | Out-Null
    Ok (Get-Content -LiteralPath (Join-Path $work 'stub.out') | Select-Object -First 1)

    # --- 1. a W1 install, then the bundle's install script ------------------------------------------
    Step 'a W1 install: HsmVector as LocalSystem, W1 state directory'
    New-Item -ItemType Directory -Force -Path $installDir | Out-Null
    Copy-Item -LiteralPath (Join-Path $Bundle 'vector') -Destination (Join-Path $installDir 'vector') -Recurse
    foreach ($dir in $root, $state, (Join-Path $state 'config'), (Join-Path $state 'data')) {
        if (-not (Test-Path -LiteralPath $dir)) {
            New-Item -ItemType Directory -Path $dir | Out-Null
            # W1 made Administrators the owner of all of it, and HSM and HSM\vector protected.
            icacls $dir /setowner '*S-1-5-32-544' | Out-Null
            if ($LASTEXITCODE -ne 0) { throw "setup: icacls /setowner on $dir failed" }
            if ($dir -eq $root -or $dir -eq $state) {
                icacls $dir /inheritance:r /grant '*S-1-5-18:(OI)(CI)F' /grant '*S-1-5-32-544:(OI)(CI)F' | Out-Null
                if ($LASTEXITCODE -ne 0) { throw "setup: icacls on $dir failed" }
            }
        }
    }
    # The command line of an agent before 0.9.8, without the local folder: the install must add it (#2118 part 8).
    $binary = '"' + (Join-Path $installDir 'vector\bin\vector.exe') + '" --config-dir "' + (Join-Path $state 'config') + '" --watch-config --threads 2'
    $upgradedBinary = '"' + (Join-Path $installDir 'vector\bin\vector.exe') + '" --config-dir "' + (Join-Path $state 'config') + '" --config-dir "' + (Join-Path $state 'local') + '" --watch-config --threads 2'
    New-Service -Name $vectorService -BinaryPathName $binary -DisplayName 'HSM Log Shipper' -StartupType Manual | Out-Null
    $qc = (sc.exe qc $vectorService | Out-String)
    if ($qc -notmatch 'SERVICE_START_NAME\s*:\s*LocalSystem') { throw "setup: the W1 HsmVector is not LocalSystem: $qc" }
    Ok 'HsmVector registered as LocalSystem, manual start'

    Step "the policy: the stub store and one channel, not the computer's own log"
    $policyText = @{
        sinkHosts        = @('localhost')
        readRoots        = @($logs)
        deletionRoots    = @($logs)
        minRetentionSecs = 86400
        eventLogChannels = @('Windows PowerShell')
    } | ConvertTo-Json
    [IO.File]::WriteAllText($policy, $policyText)
    icacls $policy /setowner '*S-1-5-32-544' | Out-Null

    Step 'the bundle with productLogs.enabled'
    $bundleCopy = Join-Path $work 'bundle'
    Copy-Item -LiteralPath $Bundle -Destination $bundleCopy -Recurse
    @{
        # The agent always speaks TLS to its server, and its Schannel check of revocation fails for this
        # test CA (no CRL distribution point): the agent leg skips verification. Vector's leg to the store
        # keeps it, against the CA trusted above.
        server      = @{ address = 'https://127.0.0.1'; port = $AgentPort; accessKey = $accessKey; allowUntrustedCertificate = $true; transport = 'http' }
        identity    = @{ computerName = 'auto'; module = 'HSM Agent' }
        sensors     = @{ computer = $false; system = $false; disk = $false; network = $false; module = $true; process = $false }
        periods     = @{ collectMs = 5000 }
        update      = @{ enabled = $false }
        productLogs = @{ enabled = $true }
    } | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $bundleCopy 'config.json') -Encoding ascii

    Step 'install-hsmagent-service.cmd'
    $rc = Invoke-Script (Join-Path $bundleCopy 'install-hsmagent-service.cmd')
    if ($rc -ne 0) { throw "install-hsmagent-service.cmd exited $rc" }
    Wait-Until 'HSMAgent running' 30 { (Get-ServiceState 'HSMAgent') -eq 'Running' } | Out-Null
    Ok 'HSMAgent running'

    # --- 2. the converted account and the folders -----------------------------------------------------
    Step 'HsmVector converted to its virtual account'
    $qc = (sc.exe qc $vectorService | Out-String); Write-Host $qc
    if ($qc -notmatch 'SERVICE_START_NAME\s*:\s*NT SERVICE\\HsmVector') { throw "the install did not convert the W1 HsmVector to NT SERVICE\HsmVector: $qc" }
    if (-not $qc.Contains($upgradedBinary)) { throw "HsmVector's command line is not: $upgradedBinary" }
    $qprivs = (sc.exe qprivs $vectorService | Out-String); Write-Host $qprivs
    $privileges = [regex]::Matches($qprivs, 'Se\w+Privilege') | ForEach-Object { $_.Value }
    if (($privileges -join ',') -ne 'SeChangeNotifyPrivilege') { throw "HsmVector's required privileges are '$($privileges -join ',')', not SeChangeNotifyPrivilege only" }
    $qsidtype = (sc.exe qsidtype $vectorService | Out-String); Write-Host $qsidtype
    if ($qsidtype -notmatch 'SERVICE_SID_TYPE\s*:\s*UNRESTRICTED') { throw "HsmVector's SID type is not unrestricted: $qsidtype" }
    Ok 'NT SERVICE\HsmVector, SeChangeNotifyPrivilege only, unrestricted SID'

    Step 'the folders'
    $rootSddl = (Get-Acl -LiteralPath $root).GetSecurityDescriptorSddlForm('Owner, Access')
    $rootExpected = ([Security.AccessControl.RawSecurityDescriptor]::new('O:BAD:PAI(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)')).GetSddlForm('Owner, Access')
    if ((Get-CanonicalSddl $rootSddl) -ne (Get-CanonicalSddl $rootExpected)) { throw "$root is $rootSddl, expected $rootExpected" }
    Ok "$root is $rootSddl"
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
    if ((Get-Content -Raw -LiteralPath $policy) -ne $policyText) { throw "the install changed the content of $policy" }

    # --- 3. fetched, handed over, applied --------------------------------------------------------------
    Step 'the host configuration fetched, handed over and applied'
    $fetch = Wait-Until "the agent to fetch $($versions[1])" 90 { Read-Jsonl 'fetches.jsonl' | Where-Object { $_.version -eq $versions[1] } | Select-Object -First 1 }
    if ($fetch.platformHeader -ne 'windows' -or $fetch.query -ne 'platform=windows') { throw "the fetch was not a Windows agent's: $($fetch | ConvertTo-Json -Compress)" }
    if (-not $fetch.agentVersion) { throw "the fetch carried no X-Agent-Version" }
    $refused = @(Read-Jsonl 'fetches.jsonl' | Where-Object { $_.refused })
    if ($refused.Count -gt 0) { throw "the stub refused a fetch: $($refused | ConvertTo-Json -Compress)" }
    Ok "fetched $($versions[1]) by agent $($fetch.agentVersion)"
    if (-not (Test-Path -LiteralPath (Join-Path $state 'handover\host-configuration.json'))) { throw "no handover\host-configuration.json" }
    Wait-Until "applied.json to say $($versions[1])" 90 { (Get-AppliedVersion) -eq $versions[1] } | Out-Null
    foreach ($file in '00-base.json', 'pipeline.json', 'source-root.json', 'source-agent-logs.json') {
        if (-not (Test-Path -LiteralPath (Join-Path $state "config\$file"))) { throw "config\$file was not written" }
    }
    Wait-Until 'HsmVector running' 60 { (Get-ServiceState $vectorService) -eq 'Running' } | Out-Null
    $qc = (sc.exe qc $vectorService | Out-String)
    if ($qc -notmatch 'AUTO_START') { throw "HsmVector is not automatic after the first non-empty configuration: $qc" }
    $vectorPid = (Get-CimInstance Win32_Service -Filter "Name='$vectorService'").ProcessId
    Ok "applied $($versions[1]); HsmVector automatic and running (pid $vectorPid)"

    # --- 4. files: delivered, read to their size, deleted or kept ------------------------------------
    Step "files under $appLog"
    New-Item -ItemType Directory -Force -Path $appLog | Out-Null
    $run = [Guid]::NewGuid().ToString('N').Substring(0, 8)
    $delivered = Join-Path $appLog 'delivered.log'
    $held = Join-Path $appLog 'held.log'
    $fresh = Join-Path $appLog 'fresh.log'
    $sizes = @{
        delivered = Write-LogFile $delivered @("e2e-delivered-1-$run", "e2e-delivered-2-$run", "e2e-delivered-3-$run") $true
        held      = Write-LogFile $held @("e2e-held-1-$run", "e2e-held-2-$run") $true
        fresh     = Write-LogFile $fresh @("e2e-fresh-1-$run") $false
    }
    # A writer on held.log that writes nothing (its change time stays three days back): only the
    # writer keeps it. A reader on delivered.log that shares delete: with POSIX semantics its name
    # goes at the delete although this handle is open; without, it would stay "delete pending".
    $writer = [IO.FileStream]::new($held, [IO.FileMode]::Append, [IO.FileAccess]::Write, [IO.FileShare]'ReadWrite, Delete')
    $reader = [IO.FileStream]::new($delivered, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]'Read, Delete')
    Ok "sizes: delivered $($sizes.delivered), held $($sizes.held), fresh $($sizes.fresh)"

    $markers = @("e2e-delivered-1-$run", "e2e-delivered-2-$run", "e2e-delivered-3-$run", "e2e-held-1-$run", "e2e-held-2-$run", "e2e-fresh-1-$run")
    $seenPositions = @{}
    $lines = Wait-Until 'every line in the store' 180 {
        foreach ($position in Get-Checkpoints) { $seenPositions[$position] = $true }
        $got = @(Read-Jsonl 'sink.jsonl' | Where-Object { $_.line.message -match "e2e-\w+-\d-$run" })
        $missing = @($markers | Where-Object { $m = $_; -not ($got | Where-Object { $_.line.message -match [regex]::Escape($m) }) })
        if ($missing.Count -eq 0) { $got } else { $null }
    }
    foreach ($entry in $lines) {
        $line = $entry.line
        if ($line.module -ne 'smoke-app' -or $line.kind -ne 'main') { throw "a line has module '$($line.module)' and kind '$($line.kind)', not smoke-app and main (from the path): $($entry | ConvertTo-Json -Compress -Depth 4)" }
        if ($line.product -ne 'gateway-eu') { throw "a line has product '$($line.product)', not the golden's gateway-eu" }
        if ($entry.tenant -ne '7:0' -or $entry.user -ne 'tenant-7') { throw "a line came as tenant $($entry.tenant) / user $($entry.user), not 7:0 / tenant-7" }
        if ($line.message -match "`r") { throw "a line kept its carriage return" }
    }
    Ok "$($lines.Count) lines in the store, module smoke-app, kind main, product gateway-eu, tenant 7:0"

    Step "the agent's own log"
    $agentLogs = Join-Path $agentData 'logs'
    $thisHost = [Net.Dns]::GetHostName()
    $report = Wait-Until 'the report of the log folder' 60 { Read-Jsonl 'folders.jsonl' | Select-Object -First 1 }
    if ($report.Module -ne 'agent' -or $report.Folder -ne $agentLogs -or $report.ComputerName -ne $thisHost) {
        throw "the agent reported $($report | ConvertTo-Json -Compress), not module agent, folder $agentLogs of $thisHost"
    }
    $own = Wait-Until "a line of the agent's own log in the store" 120 {
        Read-Jsonl 'sink.jsonl' | Where-Object { $_.line.module -eq 'agent' } | Select-Object -First 1
    }
    if ($own.line.kind -ne 'log' -or $own.line.file -ne $agentLog) { throw "the agent's line came as $($own | ConvertTo-Json -Compress -Depth 4), not kind log of $agentLog" }
    # Vector reads the log folder through its own ACE; the configuration with the access key has none.
    $vectorAccount = "NT SERVICE\$vectorService"
    $canRead = { param($path) @((Get-Acl -LiteralPath $path).Access | Where-Object { $_.IdentityReference.Value -eq $vectorAccount }).Count -gt 0 }
    if (-not (& $canRead $agentLog)) { throw "$agentLog has no ACE of $vectorAccount" }
    if (& $canRead (Join-Path $agentData 'config.json')) { throw "config.json, which holds the access key, has an ACE of $vectorAccount" }
    if (@(Read-Jsonl 'sink.jsonl' | Where-Object { ($_.line | ConvertTo-Json -Compress -Depth 6).Contains($accessKey) }).Count -gt 0) { throw "a stored line holds the access key" }
    Ok "reported as module agent, read by Vector, config.json closed to it"

    Step 'deletion'
    # The deletion rule runs at most once per deletion period (300 s, deletion_period_secs), the
    # first time when the configuration is applied, before these files existed: the next pass can
    # be a whole period away. Each wait covers one period and slack.
    $deletionWait = 420
    Wait-Until "delivered.log deleted by the agent" $deletionWait {
        foreach ($position in Get-Checkpoints) { $seenPositions[$position] = $true }
        -not (Get-ChildItem -LiteralPath $appLog -Filter 'delivered.log' -Force)
    } | Out-Null
    $reader.Dispose(); $reader = $null
    if (-not $seenPositions.ContainsKey([int64] $sizes.delivered)) { throw "no read position at delivered.log's size ($($sizes.delivered)) was seen; positions: $($seenPositions.Keys -join ', ')" }
    Ok "delivered.log gone while a reader sharing delete still held it (POSIX delete); a read position at its size ($($sizes.delivered)) was seen"
    # The deletion pass that took delivered.log saw held.log too, read to its size (both files were
    # in the store before it) and with its writer open.
    foreach ($position in Get-Checkpoints) { $seenPositions[$position] = $true }
    if (-not (Test-Path -LiteralPath $held)) { throw "held.log was deleted while its writer held it open" }
    if (-not $seenPositions.ContainsKey([int64] $sizes.held)) { throw "no read position at held.log's size ($($sizes.held)); positions: $($seenPositions.Keys -join ', ')" }
    Ok "held.log kept while its writer is open, read to its size ($($sizes.held))"
    $writer.Dispose(); $writer = $null
    Wait-Until 'held.log deleted once its writer closed' $deletionWait { -not (Test-Path -LiteralPath $held) } | Out-Null
    Ok 'held.log deleted after its writer closed'
    if (-not (Test-Path -LiteralPath $fresh)) { throw "fresh.log, delivered but within the quiet period (minRetentionSecs), was deleted" }
    Ok 'fresh.log (delivered, within the quiet period) kept'

    # --- 5. the Product logs sensors -----------------------------------------------------------------
    Step 'the Product logs sensors'
    Wait-Until "Configuration '$($versions[1]) applied', Vector running true, Sources/src-root ok" 150 {
        $values = Read-Jsonl 'sensors.jsonl'
        ($values | Where-Object { $_.Path -match 'Product logs/Configuration$' -and $_.Value -eq "$($versions[1]) applied" }) -and
        ($values | Where-Object { $_.Path -match 'Product logs/Vector running$' -and $_.Value -eq $true }) -and
        ($values | Where-Object { $_.Path -match 'Product logs/Sources/src-root$' -and $_.Value -eq 'ok' })
    } | Out-Null
    $values = Read-Jsonl 'sensors.jsonl'
    foreach ($name in 'Vector running', 'Undelivered bytes', 'Oldest undelivered', 'Errors', 'Discarded events', 'Undelivered files deleted', 'Configuration') {
        if (-not ($values | Where-Object { $_.Path -match "Product logs/$name$" })) { throw "the sensor Product logs/$name was never posted" }
    }
    $paths = @($values | ForEach-Object { $_.Path -replace '^.*?(Product logs/)', '$1' } | Sort-Object -Unique)
    Ok "posted: $($paths -join ', ')"

    # --- 5a. the computer's own log ------------------------------------------------------------------
    Step "the computer's own log, not allowed"
    $systemFile = (Get-Content -Raw -LiteralPath $SystemLogGolden | ConvertFrom-Json).files | Where-Object { $_.spec.sources.PSObject.Properties.Value.type -eq 'windows_event_log' }
    $systemSource = $systemFile.spec.sources.PSObject.Properties.Name
    $systemConfig = Join-Path $state "config\$($systemFile.name)"
    if (Test-Path -LiteralPath $systemConfig) { throw "$systemConfig was written although the policy does not allow it" }
    $refused = Wait-Until "the sensor Sources/$systemSource" 60 { Read-Jsonl 'sensors.jsonl' | Where-Object { $_.Path -match "Product logs/Sources/$systemSource$" } | Select-Object -Last 1 }
    if ($refused.Value -ne 'not applied' -or $refused.Comment -notmatch "the system log: .* is not in eventLogChannels of ") { throw "the refused source says $($refused | ConvertTo-Json -Compress)" }
    $bad = @(Read-Jsonl 'sensors.jsonl' | Where-Object { $_.Path -match 'Product logs/Configuration$' -and $_.Value -match 'not fully applied' })
    if ($bad.Count -gt 0) { throw "Configuration called the refusal a failed apply: $($bad[0] | ConvertTo-Json -Compress)" }
    Ok "$systemSource is '$($refused.Value)' [$($refused.Comment)]; Configuration says applied, the files were read"

    Step 'hsm-agent.exe --allow-system-log'
    $agentExe = Join-Path $installDir 'hsm-agent.exe'
    $writeEvent = {
        param($log, $type, $source, $id, $text)
        $said = eventcreate /T $type /ID $id /L $log /SO $source /D $text 2>&1
        if ($LASTEXITCODE -ne 0) { Write-Host "eventcreate failed ($LASTEXITCODE): $said" }
    }
    & $writeEvent 'APPLICATION' 'ERROR' 'HsmE2ESmoke' 901 "e2e-before-$run"
    $before = Get-Content -Raw -LiteralPath $policy | ConvertFrom-Json
    & $agentExe --allow-system-log | Write-Host
    if ($LASTEXITCODE -ne 0) { throw "--allow-system-log exited $LASTEXITCODE" }
    $after = Get-Content -Raw -LiteralPath $policy | ConvertFrom-Json
    if (($after.eventLogChannels -join ',') -ne 'Windows PowerShell,System,Application') { throw "eventLogChannels is now $($after.eventLogChannels -join ',')" }
    foreach ($field in 'sinkHosts', 'readRoots', 'deletionRoots', 'minRetentionSecs') {
        if (($after.$field | ConvertTo-Json -Compress) -ne ($before.$field | ConvertTo-Json -Compress)) { throw "--allow-system-log changed $field of the policy" }
    }
    Assert-Descriptor $policy 'policy'
    $hash = (Get-FileHash -LiteralPath $policy).Hash
    & $agentExe --allow-system-log | Write-Host
    if ($LASTEXITCODE -ne 0 -or (Get-FileHash -LiteralPath $policy).Hash -ne $hash) { throw "a second --allow-system-log exited $LASTEXITCODE or changed the policy" }
    Wait-Until "$systemConfig" 120 { Test-Path -LiteralPath $systemConfig } | Out-Null
    Ok 'both channels added, the rest of the policy kept, the source applied without a new version'

    Step 'real events of both channels'
    $systemLines = { @(Read-Jsonl 'sink.jsonl' | ForEach-Object { $_.line } | Where-Object { $_.module -eq 'system' }) }
    $sent = 0
    Wait-Until 'the subscription to both channels' 150 {
        if ($sent % 10 -eq 0) {
            & $writeEvent 'APPLICATION' 'INFORMATION' 'HsmE2ESmoke' 902 "e2e-probe-$run"
            & $writeEvent 'SYSTEM' 'INFORMATION' 'HsmE2ESmokeSys' 902 "e2e-probe-$run"
        }
        $script:sent++
        $channels = @(& $systemLines | Where-Object { $_.message -match "e2e-probe-$run" } | ForEach-Object { $_.channel } | Sort-Object -Unique)
        $channels.Count -eq 2
    } | Out-Null
    $expected = @(
        @('APPLICATION', 'ERROR', 'HsmE2ESmoke', 'error'), @('APPLICATION', 'WARNING', 'HsmE2ESmoke', 'warning'), @('APPLICATION', 'INFORMATION', 'HsmE2ESmoke', 'info'),
        @('SYSTEM', 'ERROR', 'HsmE2ESmokeSys', 'error'), @('SYSTEM', 'WARNING', 'HsmE2ESmokeSys', 'warning'), @('SYSTEM', 'INFORMATION', 'HsmE2ESmokeSys', 'info'))
    # The agent's own provider first, so a line of it would be in the store before the ones waited for.
    [Diagnostics.EventLog]::WriteEntry('HSMAgent', "e2e-own-$run", [Diagnostics.EventLogEntryType]::Error, 0)
    if (-not (Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = 'HSMAgent' } -MaxEvents 1 -ErrorAction SilentlyContinue)) { throw "setup: no event of the provider HSMAgent in the Application log" }
    foreach ($e in $expected) { & $writeEvent $e[0] $e[1] $e[2] 903 "e2e-level-$($e[1])-$run" }
    foreach ($e in $expected) {
        $line = Wait-Until "the $($e[0]) event $($e[1])" 60 {
            & $systemLines | Where-Object { $_.message -match "e2e-level-$($e[1])-$run" -and $_.channel -eq $e[0] } | Select-Object -First 1
        }
        if ($line.level -ne $e[3] -or $line.provider -ne $e[2] -or "$($line.event_id)" -ne '903') {
            throw "the event $($e -join ' ') came as $($line | ConvertTo-Json -Compress)"
        }
        Write-Host "  $($line | ConvertTo-Json -Compress)"
    }
    Ok 'every level of both channels read by Vector as NT SERVICE\HsmVector'

    Step 'HsmVector stopped and started'
    Stop-Service -Name $vectorService
    & $writeEvent 'APPLICATION' 'WARNING' 'HsmE2ESmoke' 904 "e2e-stopped-$run"
    Start-Service -Name $vectorService
    Wait-Until 'the event written while Vector was stopped' 90 { & $systemLines | Where-Object { $_.message -match "e2e-stopped-$run" } } | Out-Null
    & $writeEvent 'APPLICATION' 'INFORMATION' 'HsmE2ESmoke' 905 "e2e-last-$run"
    Wait-Until 'an event written after the start' 90 { & $systemLines | Where-Object { $_.message -match "e2e-last-$run" } } | Out-Null
    $all = & $systemLines
    foreach ($text in @("e2e-stopped-$run", "e2e-last-$run") ) {
        $count = @($all | Where-Object { $_.message -match $text }).Count
        if ($count -ne 1) { throw "$text is stored $count times" }
    }
    foreach ($e in $expected) {
        $count = @($all | Where-Object { $_.message -match "e2e-level-$($e[1])-$run" -and $_.channel -eq $e[0] }).Count
        if ($count -ne 1) { throw "the $($e[0]) event $($e[1]) is stored $count times" }
    }
    if (@($all | Where-Object { $_.message -match "e2e-before-$run" }).Count -gt 0) { throw "an event from before the command was read" }
    if (@($all | Where-Object { $_.provider -eq 'HSMAgent' -or $_.message -match "e2e-own-$run" }).Count -gt 0) { throw "an event of the agent's own provider was stored" }
    Ok 'nothing lost or repeated over a restart; nothing from before the command; none of the agent''s own events'
    Write-Host "events of the machine's own providers read meanwhile:"
    $all | Where-Object { $_.provider -notmatch '^HsmE2E' } | Group-Object provider, channel, level | ForEach-Object { Write-Host "  $($_.Count) x $($_.Name)" }
    $all | Where-Object { $_.provider -notmatch '^HsmE2E' } | Select-Object -First 5 | ForEach-Object { Write-Host "  $($_ | ConvertTo-Json -Compress)" }
    $vectorPid = (Get-CimInstance Win32_Service -Filter "Name='$vectorService'").ProcessId

    # --- 6. a second version with the Event Log ------------------------------------------------------
    Step "a second version ($($versions[2])) with the Event Log source"
    Invoke-RestMethod -Method Post -Uri "https://127.0.0.1:$AgentPort/control/phase/2" | Out-Null
    Wait-Until "the agent to fetch $($versions[2])" 90 { Read-Jsonl 'fetches.jsonl' | Where-Object { $_.version -eq $versions[2] } } | Out-Null
    Wait-Until "applied.json to say $($versions[2])" 90 { (Get-AppliedVersion) -eq $versions[2] } | Out-Null
    if (-not (Test-Path -LiteralPath (Join-Path $state 'config\source-events.json'))) { throw "config\source-events.json was not written" }
    if (Test-Path -LiteralPath $systemConfig) { throw "$systemConfig stayed although the second version has no system log" }
    Wait-Until 'HsmVector running' 60 { (Get-ServiceState $vectorService) -eq 'Running' } | Out-Null
    $newPid = (Get-CimInstance Win32_Service -Filter "Name='$vectorService'").ProcessId
    Ok "applied $($versions[2]); Vector $(if ($newPid -eq $vectorPid) { "reloaded in place (pid $newPid)" } else { "restarted (pid $vectorPid -> $newPid)" })"
    $event = "e2e-event-$run"
    $sent = 0
    Wait-Until "the Application event '$event' in the store" 150 {
        # Only new events are read, so one is written every 10 s until the subscription has started.
        if ($sent % 10 -eq 0) {
            # Windows refused the first write once ("Access is denied", CI run 48814916080); why is not known. A refused
            # write is written again like an unread one; if none gets through, the wait ends in its own error.
            $said = eventcreate /T ERROR /ID 900 /L APPLICATION /SO HsmE2ESmoke /D "$event" 2>&1
            if ($LASTEXITCODE -ne 0) { Write-Host "eventcreate failed ($LASTEXITCODE), written again in 10 s: $said" }
        }
        $script:sent++
        # Until Vector has the second version, the computer's own log (step 5a) stores it, as the module system.
        Read-Jsonl 'sink.jsonl' | Where-Object { $_.line.module -ne 'system' -and ($_.line | ConvertTo-Json -Compress -Depth 6) -match [regex]::Escape($event) } | Select-Object -First 1
    } | ForEach-Object {
        if ($_.line.module -ne 'windows' -or $_.line.kind -ne 'events') { throw "the event came with module '$($_.line.module)' and kind '$($_.line.kind)', not windows and events" }
        Ok "Application event delivered (read by Vector as NT SERVICE\HsmVector): $($_.line | ConvertTo-Json -Compress -Depth 3)"
    }
    Wait-Until "Configuration '$($versions[2]) applied'" 150 {
        Read-Jsonl 'sensors.jsonl' | Where-Object { $_.Path -match 'Product logs/Configuration$' -and $_.Value -eq "$($versions[2]) applied" }
    } | Out-Null
    Ok "Configuration '$($versions[2]) applied' posted"

    # --- 7. uninstall ------------------------------------------------------------------------------
    Step 'uninstall-hsmagent-service.cmd'
    $appBefore = (Get-Acl -LiteralPath $app).GetSecurityDescriptorSddlForm('All')
    $appLogBefore = (Get-Acl -LiteralPath $appLog).GetSecurityDescriptorSddlForm('All')
    $freshBefore = Get-FileHash -LiteralPath $fresh
    $rc = Invoke-Script (Join-Path $bundleCopy 'uninstall-hsmagent-service.cmd')
    if ($rc -ne 0) { throw "uninstall-hsmagent-service.cmd exited $rc" }
    foreach ($name in 'HSMAgent', $vectorService) {
        Wait-Until "$name removed" 60 { (Get-ServiceState $name) -eq 'absent' } | Out-Null
    }
    if (Test-Path -LiteralPath (Join-Path $installDir 'vector')) { throw "the uninstall left $installDir\vector" }
    foreach ($kept in $logs, $policy, (Join-Path $state 'data'), $fresh) {
        if (-not (Test-Path -LiteralPath $kept)) { throw "the uninstall removed $kept" }
    }
    foreach ($path in $logs, (Join-Path $state 'data')) {
        $sddl = (Get-Acl -LiteralPath $path).GetSecurityDescriptorSddlForm('Access')
        if ($sddl.Contains($vectorSid)) { throw "the uninstall left HsmVector's ACE on ${path}: $sddl" }
    }
    if ((Get-Acl -LiteralPath $app).GetSecurityDescriptorSddlForm('All') -ne $appBefore) { throw "the uninstall changed the security of $app" }
    if ((Get-Acl -LiteralPath $appLog).GetSecurityDescriptorSddlForm('All') -ne $appLogBefore) { throw "the uninstall changed the security of $appLog" }
    if ((Get-FileHash -LiteralPath $fresh).Hash -ne $freshBefore.Hash) { throw "the uninstall changed $fresh" }
    Ok "services removed; $logs, the policy and data\ kept without HsmVector's ACE; $app untouched"

    # --- 8. the agent's log -------------------------------------------------------------------------
    Step "the agent's log"
    Assert-AgentLog (Get-AgentLog)

    $failed = $false
    Write-Host 'product logs end-to-end smoke ok'
}
catch {
    $failure = $_
    try { Show-Diagnostics } catch { Write-Host "(the diagnostics failed too: $($_.Exception.Message))" }
    throw "product logs end-to-end smoke failed: $($failure.Exception.Message)"
}
finally {
    if ($reader) { $reader.Dispose() }
    if ($writer) { $writer.Dispose() }
    if ($stub -and -not $stub.HasExited) { Stop-Process -Id $stub.Id -Force -ErrorAction SilentlyContinue }
    if ($certThumbprint) {
        $rootStore = [Security.Cryptography.X509Certificates.X509Store]::new('Root', 'LocalMachine')
        $rootStore.Open('ReadWrite')
        $rootStore.Certificates | Where-Object { $_.Thumbprint -eq $certThumbprint } | ForEach-Object { $rootStore.Remove($_) }
        $rootStore.Close()
    }
    if ($failed) {
        # Leave the machine as the next step expects it: no services of ours.
        foreach ($name in 'HSMAgent', $vectorService) {
            if ((Get-ServiceState $name) -ne 'absent') {
                Stop-Service -Name $name -Force -ErrorAction SilentlyContinue
                sc.exe delete $name | Out-Null
            }
        }
    }
}
