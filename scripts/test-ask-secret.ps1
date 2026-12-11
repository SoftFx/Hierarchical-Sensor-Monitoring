#Requires -Version 5.1
<#
.SYNOPSIS
Runs scripts/ask-secret.ps1 against a server of its own and checks what it answers and what it leaves.

.DESCRIPTION
The helper is started the way an agent starts it, the value piped to it (-StdIn), against an HTTP
server on this machine that plays the HSM server and Telegram. Every run is checked for its exit
code, its answer, the file it leaves (content and access) and what reached the server, and no
answer may hold the value. What needs a person at a keyboard (the hidden input, the window the
helper opens) is not covered: the helper that would run in that window is run with -StdIn instead,
and what it writes for the helper that opened the window (-ResultFile) is checked like its answer.

The file is saved with a UTF-8 BOM: a path with letters outside ASCII is among the checks, and
Windows PowerShell reads a file without it in the code page of the system.

.EXAMPLE
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\test-ask-secret.ps1

.EXAMPLE
pwsh -NoProfile -File scripts\test-ask-secret.ps1 -PowerShell pwsh.exe
#>
[CmdletBinding()]
param(
    # The PowerShell the helper runs under. Default: the one that runs this test.
    [string] $PowerShell
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2.0

$helper = Join-Path $PSScriptRoot 'ask-secret.ps1'
$powerShell = if ($PowerShell) { (Get-Command $PowerShell).Source } else { (Get-Process -Id $PID).Path }
# Windows PowerShell, whoever runs this test: the PowerShell that sets PSModulePath.
$windowsPowerShell = (Get-Command powershell.exe).Source

$failures = [System.Collections.Generic.List[string]]::new()
$checks = 0

function Confirm-That([string] $What, [bool] $Holds, [string] $Unless) {
    $script:checks++
    if ($Holds) {
        Write-Host "  ok    $What" -ForegroundColor Green
    } else {
        Write-Host "  FAIL  ${What}: $Unless" -ForegroundColor Red
        $script:failures.Add($What)
    }
}

function Quote-IfNeeded([string] $Argument) {
    if ($Argument -match '[\s"]') {
        return '"' + $Argument + '"'
    }
    return $Argument
}

function Test-IsThere([string] $Path) {
    return $null -ne (Get-Item -LiteralPath $Path -Force -ErrorAction SilentlyContinue)
}

# A junction of the test, remembered: before the folder of the test goes, every link is removed
# alone, and nothing it leads to.
function New-TestJunction([string] $Path, [string] $Target) {
    $null = New-Item -ItemType Junction -Path $Path -Target $Target
    $script:links.Add($Path)
}

function Remove-Link([string] $Path) {
    $item = Get-Item -LiteralPath $Path -Force -ErrorAction SilentlyContinue
    if ($item -and $item.LinkType) {
        [IO.Directory]::Delete($Path)
    }
}

# A process of the helper's own, with nothing on its standard input unless a value is given. The
# answer is read as UTF-8, the encoding the helper writes when it is captured. With -KeepInputOpen
# the standard input stays open and empty after the value, as the shell of an agent leaves it: the
# helper must leave by itself from there. -WorkingDirectory: the folder it runs in, the one of this
# test unless given.
function Invoke-Process([string] $File, [string] $CommandLine, [string] $Value, [hashtable] $Environment, [switch] $KeepInputOpen, [string] $WorkingDirectory) {
    $startInfo = New-Object System.Diagnostics.ProcessStartInfo
    $startInfo.FileName = $File
    $startInfo.Arguments = $CommandLine
    if ($WorkingDirectory) {
        $startInfo.WorkingDirectory = $WorkingDirectory
    }
    $startInfo.UseShellExecute = $false
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError = $true
    $startInfo.RedirectStandardInput = $true
    $startInfo.StandardOutputEncoding = [Text.UTF8Encoding]::new($false)
    $startInfo.StandardErrorEncoding = [Text.UTF8Encoding]::new($false)
    foreach ($name in $Environment.Keys) {
        $startInfo.EnvironmentVariables[$name] = $Environment[$name]
    }
    $process = [Diagnostics.Process]::Start($startInfo)
    try {
        $answer = $process.StandardOutput.ReadToEndAsync()
        $errors = $process.StandardError.ReadToEndAsync()
        if ($null -ne $Value) {
            $process.StandardInput.WriteLine($Value)
            $process.StandardInput.Flush()
        }
        if (-not $KeepInputOpen) {
            $process.StandardInput.Close()
        }
        if (-not $process.WaitForExit(120000)) {
            $process.Kill()
            throw "The helper did not exit within 2 minutes: $CommandLine"
        }
        return [pscustomobject]@{ Code = $process.ExitCode; Out = $answer.Result; Err = $errors.Result }
    } finally {
        $process.Dispose()
    }
}

# The helper as an agent starts it: a process of its own, the value on its standard input.
function Invoke-Helper([string[]] $Arguments, [string] $Value, [hashtable] $Environment = @{}, [switch] $KeepInputOpen, [string] $WorkingDirectory) {
    $commandLine = (@('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $helper) + $Arguments | ForEach-Object { Quote-IfNeeded $_ }) -join ' '
    return Invoke-Process $powerShell $commandLine $Value $Environment -KeepInputOpen:$KeepInputOpen -WorkingDirectory $WorkingDirectory
}

# A command line as the helper prints it for a person's terminal: taken by cmd as it is.
function Invoke-CommandLine([string] $CommandLine, [string] $WorkingDirectory) {
    return Invoke-Process $env:ComSpec ('/d /c "' + $CommandLine + '"') $null @{} -WorkingDirectory $WorkingDirectory
}

# A run of the helper with a value, and what it must never do: say the value, or the part of it
# that is the secret. The file the run writes for the helper that opened a window (-ResultFile)
# is read as what it says.
function Invoke-WithSecret([string[]] $Arguments, [string] $Value, [hashtable] $Environment = @{}) {
    $run = Invoke-Helper $Arguments $Value $Environment
    $secret = $Value.Trim()
    if ($Value -match '^[0-9]+:(.+)$') {
        $secret = $Matches[1]
    } elseif ($Value -match '\.([A-Za-z0-9_-]{20,})$') {
        $secret = $Matches[1]
    }
    if ($secret.Length -ge 8) {
        $said = @($run.Out, $run.Err)
        $resultIndex = [Array]::IndexOf($Arguments, '-ResultFile')
        $what = 'the answer holds'
        if ($resultIndex -ge 0 -and (Test-IsThere $Arguments[$resultIndex + 1])) {
            $said += [IO.File]::ReadAllText($Arguments[$resultIndex + 1])
            $what = 'the answer and the result file hold'
        }
        $leaked = $false
        foreach ($text in $said) {
            if ($text.Contains($secret)) {
                $leaked = $true
            }
        }
        Confirm-That "$what no part of the value ($($Arguments -join ' '))" (-not $leaked) "it is in the answer: $($run.Out) $($run.Err)"
    }
    return $run
}

# The requests that reached the server, as an array even when there are none.
function Get-Requests {
    return ,@(Get-Content -LiteralPath $script:logPath -ErrorAction SilentlyContinue)
}

function Clear-Requests {
    if (Test-IsThere $script:logPath) {
        Remove-Item -LiteralPath $script:logPath -Force
    }
}

# Who can read the file: the accounts of the helper and nobody else, inherited from nowhere.
function Get-AccessOf([string] $Path) {
    $acl = Get-Acl -LiteralPath $Path
    $rules = @($acl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier]) | ForEach-Object { $_.IdentityReference.Value + ':' + $_.AccessControlType } | Sort-Object)
    return "protected=$($acl.AreAccessRulesProtected) rules=$($rules -join ',')"
}

$expectedAccess = 'protected=True rules=' + ((@('S-1-5-18', 'S-1-5-32-544', [Security.Principal.WindowsIdentity]::GetCurrent().User.Value) | ForEach-Object { $_ + ':Allow' } | Sort-Object) -join ',')

# What the helper leaves behind: the file with exactly the expected bytes, private, and nothing
# else next to it.
function Confirm-SavedFile([string] $Path, [string] $ExpectedContent) {
    Confirm-That "$Path is there" (Test-IsThere $Path) 'it is not'
    if (-not (Test-IsThere $Path)) {
        return
    }
    $expected = [Text.Encoding]::UTF8.GetBytes($ExpectedContent)
    $actual = [IO.File]::ReadAllBytes($Path)
    Confirm-That 'its content is exact: no BOM, one line, the line feed alone' ([Convert]::ToBase64String($expected) -eq [Convert]::ToBase64String($actual)) "it is [$([Text.Encoding]::UTF8.GetString($actual) -replace "`r", '\r' -replace "`n", '\n')]"
    Confirm-That "only the user account, SYSTEM and Administrators can read it" ((Get-AccessOf $Path) -eq $expectedAccess) "access is $(Get-AccessOf $Path)"
    $others = @(Get-ChildItem -LiteralPath (Split-Path -Parent $Path) -Force | Where-Object { $_.FullName -ne $Path })
    Confirm-That 'nothing is left next to it' ($others.Count -eq 0) "there are: $(($others | ForEach-Object { $_.Name }) -join ', ')"
}

function Confirm-NothingSaved([string] $Path) {
    Confirm-That "$Path is not there" (-not (Test-IsThere $Path)) 'it is'
}


Write-Host "ask-secret.ps1 under $powerShell"

$root = Join-Path ([IO.Path]::GetTempPath()) "hsm-ask-secret-test-$PID-$([guid]::NewGuid().ToString('N'))"
$null = New-Item -ItemType Directory -Path $root
$server = $null
$links = [System.Collections.Generic.List[string]]::new()

try {
    # --- The server ---------------------------------------------------------------------------------------------

    # A port nothing listens on, and the port of the server.
    $probe = New-Object Net.Sockets.TcpListener([Net.IPAddress]::Loopback, 0)
    $probe.Start()
    $closedPort = $probe.LocalEndpoint.Port
    $probe.Stop()
    $probe = New-Object Net.Sockets.TcpListener([Net.IPAddress]::Loopback, 0)
    $probe.Start()
    $port = $probe.LocalEndpoint.Port
    $probe.Stop()
    $hsm = "http://127.0.0.1:$port"

    # ::1 as well, where the server can be listened on from it: the same port.
    $prefix6 = $null
    $probe = New-Object System.Net.HttpListener
    $probe.Prefixes.Add("http://[::1]:$port/")
    try {
        $probe.Start()
        $prefix6 = "http://[::1]:$port/"
    } catch {
        $prefix6 = $null
    } finally {
        $probe.Close()
    }

    # Tokens of the shape the servers give: 77 characters for HSM, 46 for Telegram.
    $goodToken = 'hsm_pat_v1_' + ('A' * 22) + '.' + ('b' * 43)
    $forbiddenToken = 'hsm_pat_v1_' + ('C' * 22) + '.' + ('d' * 43)
    $otherToken = 'hsm_pat_v1_' + ('E' * 22) + '.' + ('f' * 43)
    $botGood = '1234567890:AAHdqTcvCH1vGWJxfSeofSAs0K5PALDsawQ'
    $botNoName = '1234567890:AAAAa-bot-whose-user-name-is-missing'
    $botNoVerdict = '1234567890:AAAAan-answer-that-judges-no-token'
    $botBusy = '1234567890:AAAAa-bot-asked-about-too-often'
    $botDown = '1234567890:AAAAa-bot-while-telegram-is-down'
    $botGone = '1234567890:AAAAa-bot-that-is-not-found'
    $botOther = '1234567890:AAAAanother-token-of-another-bot'
    # Typed with a Russian keyboard layout, where the keys of abcdef give фисвуа and a digit and a
    # colon stay the same (#2165). Nothing shows it, for the value is typed hidden.
    $tokenInRussian = 'фисвуа' * 13
    $botInRussian = '1234567890:' + ('Фисвуа' * 6)
    # Their check makes a file, or a link to a folder, stand at the path the helper will save to: a
    # second run that saved first, while this one waited for the value.
    $appearingToken = 'hsm_pat_v1_' + ('G' * 22) + '.' + ('h' * 43)
    $linkToken = 'hsm_pat_v1_' + ('I' * 22) + '.' + ('j' * 43)
    # Its check turns a link of the way elsewhere: into a repository, while the value is typed.
    $switchingToken = 'hsm_pat_v1_' + ('K' * 22) + '.' + ('l' * 43)

    $logPath = Join-Path $root 'requests.log'
    $meanwhileFolder = Join-Path $root 'meanwhile'
    $decoy = Join-Path $root 'decoy'
    $dotfiles = Join-Path $root 'dotfiles'
    $switchLink = Join-Path $root 'switch'
    $switchTo = Join-Path $dotfiles 'notes'
    $null = New-Item -ItemType Directory -Path $meanwhileFolder, $decoy, (Join-Path $dotfiles '.git'), $switchTo, (Join-Path $root 'outside')
    $meanwhileFile = Join-Path $meanwhileFolder 'hsm-auth.header'
    $server = Start-Job -ArgumentList "$hsm/", $logPath, $goodToken, $forbiddenToken, $botGood, $botNoName, $botNoVerdict, $botBusy, $botDown, $botGone, $prefix6, $appearingToken, $linkToken, $meanwhileFile, $decoy, $switchingToken, $switchLink, $switchTo -ScriptBlock {
        param($Prefix, $LogPath, $GoodToken, $ForbiddenToken, $BotGood, $BotNoName, $BotNoVerdict, $BotBusy, $BotDown, $BotGone, $Prefix6, $AppearingToken, $LinkToken, $MeanwhileFile, $Decoy, $SwitchingToken, $SwitchLink, $SwitchTo)

        $listener = New-Object System.Net.HttpListener
        $listener.Prefixes.Add($Prefix)
        if ($Prefix6) {
            $listener.Prefixes.Add($Prefix6)
        }
        $listener.Start()
        [IO.File]::WriteAllText("$LogPath.ready", '')
        while ($listener.IsListening) {
            try { $context = $listener.GetContext() } catch { break }
            $request = $context.Request
            $response = $context.Response
            $status = 404
            $body = ''
            $location = $null
            try {
                [IO.File]::AppendAllText($LogPath, ("{0} {1} [{2}]`n" -f $request.HttpMethod, $request.RawUrl, $request.Headers['Authorization']))
                if ($request.RawUrl -eq '/api/v1/products') {
                    if ($request.Headers['Authorization'] -eq "Bearer $GoodToken") {
                        $status = 200
                        $body = '[]'
                    } elseif ($request.Headers['Authorization'] -eq "Bearer $ForbiddenToken") {
                        $status = 403
                        $body = '{"error":"forbidden"}'
                    } elseif ($request.Headers['Authorization'] -eq "Bearer $AppearingToken") {
                        # A second run that saved first: the file is there by the time this one saves.
                        [IO.File]::WriteAllText($MeanwhileFile, 'the file of another run')
                        $status = 200
                        $body = '[]'
                    } elseif ($request.Headers['Authorization'] -eq "Bearer $LinkToken") {
                        # A link to a folder stands at the path by the time this one saves.
                        $null = New-Item -ItemType Junction -Path $MeanwhileFile -Target $Decoy
                        $status = 200
                        $body = '[]'
                    } elseif ($request.Headers['Authorization'] -eq "Bearer $SwitchingToken") {
                        # A link of the way is turned elsewhere while the value is typed: into a repository.
                        [IO.Directory]::Delete($SwitchLink)
                        $null = New-Item -ItemType Junction -Path $SwitchLink -Target $SwitchTo
                        $status = 200
                        $body = '[]'
                    } else {
                        $status = 401
                        $body = '{"error":"A valid bearer token is required."}'
                    }
                } elseif ($request.RawUrl -eq '/elsewhere/api/v1/products') {
                    # A redirect to the right place: the helper must not follow it with the token.
                    $status = 302
                    $location = '/api/v1/products'
                } elseif ($request.RawUrl -eq '/broken/api/v1/products') {
                    $status = 500
                    $body = '{"error":"boom"}'
                } elseif ($request.RawUrl -match '^/bot(.+)/getMe$') {
                    $botToken = $Matches[1]
                    if ($botToken -eq $BotGood) {
                        $status = 200
                        $body = '{"ok":true,"result":{"id":4242,"is_bot":true,"first_name":"HSM test","username":"hsm_test_bot"}}'
                    } elseif ($botToken -eq $BotNoName) {
                        $status = 200
                        $body = '{"ok":true,"result":{"id":1,"is_bot":true}}'
                    } elseif ($botToken -eq $BotNoVerdict) {
                        $status = 200
                        $body = '{"ok":false,"error_code":401}'
                    } elseif ($botToken -eq $BotBusy) {
                        # Telegram asks to wait: the token was not judged.
                        $status = 429
                        $body = '{"ok":false,"error_code":429,"description":"Too Many Requests: retry after 7","parameters":{"retry_after":7}}'
                    } elseif ($botToken -eq $BotDown) {
                        $status = 503
                        $body = '{"ok":false,"error_code":503,"description":"Internal Server Error"}'
                    } elseif ($botToken -eq $BotGone) {
                        $status = 404
                        $body = '{"ok":false,"error_code":404,"description":"Not Found"}'
                    } else {
                        $status = 401
                        $body = '{"ok":false,"error_code":401,"description":"Unauthorized"}'
                    }
                }
                $bytes = [Text.Encoding]::UTF8.GetBytes($body)
                $response.ContentType = 'application/json'
                $response.StatusCode = $status
                if ($location) {
                    $response.AddHeader('Location', $location)
                }
                $response.ContentLength64 = $bytes.Length
                if ($bytes.Length -gt 0) {
                    $response.OutputStream.Write($bytes, 0, $bytes.Length)
                }
            } catch {
                # A client that left early: the next one is waited for.
            } finally {
                $response.Close()
            }
        }
    }

    $deadline = (Get-Date).AddSeconds(60)
    while (-not (Test-IsThere "$logPath.ready") -and (Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 200
    }
    if (-not (Test-IsThere "$logPath.ready")) {
        throw "The server of the test did not start: $(Receive-Job $server -Keep 2>&1 | Out-String)"
    }

    $file = Join-Path $root 'token\hsm-auth.header'
    $botFile = Join-Path $root 'bot\telegram-bot.json'
    $botOtherFile = Join-Path $root 'bot\other.json'
    $resultFile = Join-Path $root 'result\said.result'
    $telegram = @{ HSM_ASK_SECRET_TELEGRAM_API = $hsm }

    # --- Wrong use -------------------------------------------------------------------------------------------------

    Write-Host "`nWrong use"

    $run = Invoke-Helper @() $null
    Confirm-That 'no kind: exit 1, and how to use it' ($run.Code -eq 1 -and $run.Out -like '*Pass -Kind token or -Kind bot-token*') "exit $($run.Code): $($run.Out)"

    $run = Invoke-Helper @('-Kind', 'token') $null
    Confirm-That 'kind token without a server: exit 1' ($run.Code -eq 1 -and $run.Out -like '*Kind token needs -Server*') "exit $($run.Code): $($run.Out)"

    $run = Invoke-Helper @('-Kind', 'token', '-Server', 'http://hsm.example.com', '-DryRun') $null
    Confirm-That 'plain http to another machine: exit 1, the token would travel in clear' ($run.Code -eq 1 -and $run.Out -like '*Plain http:// is taken from localhost*') "exit $($run.Code): $($run.Out)"

    $run = Invoke-Helper @('-Kind', 'token', '-Server', 'https://user:pw@hsm.example.com', '-DryRun') $null
    Confirm-That 'a password in the address: exit 1, and the password is not repeated' ($run.Code -eq 1 -and $run.Out -like '*without a password*' -and -not $run.Out.Contains('user:pw')) "exit $($run.Code): $($run.Out)"

    $run = Invoke-Helper @('-Kind', 'token', '-Server', 'https://hsm.example.com/a$b', '-DryRun') $null
    Confirm-That 'a character a shell would read, in the address: exit 1, and the address is not repeated' ($run.Code -eq 1 -and $run.Out.Contains('of letters, digits and -._~:/[] alone') -and -not $run.Out.Contains('a$b')) "exit $($run.Code): $($run.Out)"

    $run = Invoke-Helper @('-Kind', 'bot-token', '-Server', $hsm, '-DryRun') $null
    Confirm-That 'kind bot-token with a server: exit 1' ($run.Code -eq 1 -and $run.Out -like '*takes no -Server*') "exit $($run.Code): $($run.Out)"

    # --- A personal token -----------------------------------------------------------------------------------------

    Write-Host "`nA personal token"

    Clear-Requests
    $run = Invoke-WithSecret @('-Kind', 'token', '-Server', $hsm, '-OutFile', $file, '-StdIn') $goodToken
    Confirm-That 'a token the server knows: exit 0' ($run.Code -eq 0) "exit $($run.Code): $($run.Out) $($run.Err)"
    Confirm-That 'it says the check accepted it and what was saved' ($run.Out -like "*accepted (HTTP 200)*" -and $run.Out -like "*Saved $file*: personal token, $($goodToken.Length) characters*") $run.Out
    Confirm-That 'everything it says is on one stream: nothing on the error stream' ($run.Err -eq '') "the error stream holds: $($run.Err)"
    Confirm-That 'it says what is shown while the token is typed: an asterisk per character, nothing of the token' ($run.Out -like '*An asterisk is shown for each character, nothing of the token itself*') $run.Out
    $requests = Get-Requests
    Confirm-That 'exactly one request reached the server, with the token as its bearer' ($requests.Count -eq 1 -and $requests[0] -eq "GET /api/v1/products [Bearer $goodToken]") "the requests are: $($requests -join '; ')"
    Confirm-SavedFile $file "Authorization: Bearer $goodToken`n"

    Remove-Item -LiteralPath $file -Force
    Clear-Requests
    $run = Invoke-WithSecret @('-Kind', 'token', '-Server', $hsm, '-OutFile', $file, '-StdIn') "  $goodToken  "
    $requests = Get-Requests
    Confirm-That 'spaces around the token are cut away: exit 0, the token alone is sent' ($run.Code -eq 0 -and $requests.Count -eq 1 -and $requests[0] -eq "GET /api/v1/products [Bearer $goodToken]") "exit $($run.Code): $($run.Out); the requests are: $($requests -join '; ')"
    Remove-Item -LiteralPath $file -Force

    # A proxy of the environment does not take a token off this machine: to an address of this
    # machine the request goes there directly. PowerShell 7 reads these variables itself; the
    # proxy named answers nothing.
    Clear-Requests
    $proxy = @{ HTTP_PROXY = "http://127.0.0.1:$closedPort"; HTTPS_PROXY = "http://127.0.0.1:$closedPort"; ALL_PROXY = "http://127.0.0.1:$closedPort" }
    $run = Invoke-WithSecret @('-Kind', 'token', '-Server', $hsm, '-OutFile', $file, '-StdIn') $goodToken $proxy
    $requests = Get-Requests
    Confirm-That 'a proxy in the environment: exit 0, and the token reached this machine alone' ($run.Code -eq 0 -and $requests.Count -eq 1 -and $requests[0] -eq "GET /api/v1/products [Bearer $goodToken]") "exit $($run.Code): $($run.Out); the requests are: $($requests -join '; ')"
    Remove-Item -LiteralPath $file -Force -ErrorAction SilentlyContinue

    # Started through a shell that began in PowerShell 7, PSModulePath names the modules of
    # PowerShell 7 first: Windows PowerShell would load those, and Get-Acl and Set-Acl would fail
    # on what is saved.
    $modulesOf7 = $null
    $pwshOf7 = Get-Command pwsh -ErrorAction SilentlyContinue
    if ($pwshOf7) {
        $of7 = @(& $pwshOf7.Source -NoProfile -Command 'Write-Output "$PSHOME\Modules"' | Select-Object -First 1)
        if ($of7.Count -eq 1 -and (Test-IsThere $of7[0])) {
            $modulesOf7 = $of7[0]
        }
    }
    if ($modulesOf7) {
        Clear-Requests
        $from7 = @{ PSModulePath = "$modulesOf7;$env:PSModulePath" }
        $run = Invoke-WithSecret @('-Kind', 'token', '-Server', $hsm, '-OutFile', $file, '-StdIn') $goodToken $from7
        Confirm-That 'PSModulePath with the modules of PowerShell 7 in front, as a shell that began there leaves it: exit 0, and the token was sent' ($run.Code -eq 0 -and (Get-Requests).Count -eq 1) "exit $($run.Code): $($run.Out)"
        Confirm-SavedFile $file "Authorization: Bearer $goodToken`n"
    } else {
        Write-Host '  ..    PowerShell 7 is not installed here: its modules are not put in front of PSModulePath' -ForegroundColor Yellow
    }
    Remove-Item -LiteralPath $file -Force -ErrorAction SilentlyContinue

    # Run in a session (.\ask-secret.ps1), the helper leaves the PSModulePath of that session as
    # it was: the one it sets under Windows PowerShell is for its own run alone. The helper is
    # called in the session of a launcher here, not started as a process of its own, and under
    # Windows PowerShell whoever runs this test: there the path is set, and there it is to come
    # back.
    $inSession = Join-Path $root 'in-session.ps1'
    $ownModules = "$root\modules-of-nobody;"
    [IO.File]::WriteAllText($inSession, "`$before = '$ownModules' + `$env:PSModulePath`r`n`$env:PSModulePath = `$before`r`n& `"$helper`" -Kind token -Server `"$hsm`" -OutFile `"$file`" -StdIn`r`nWrite-Output ('after: ' + (`$env:PSModulePath -eq `$before))`r`n")
    $run = Invoke-Process $windowsPowerShell "-NoProfile -ExecutionPolicy Bypass -File `"$inSession`"" $goodToken @{}
    Confirm-That 'run in a session of Windows PowerShell, the helper saves the token and gives the PSModulePath of the session back' ($run.Out.Contains("Saved $file") -and $run.Out -like '*after: True*' -and -not $run.Out.Contains(('b' * 43))) "exit $($run.Code): $($run.Out) $($run.Err)"
    Remove-Item -LiteralPath $file -Force -ErrorAction SilentlyContinue

    Clear-Requests
    $run = Invoke-WithSecret @('-Kind', 'token', '-Server', $hsm, '-OutFile', $file, '-StdIn') " `t "
    Confirm-That 'spaces alone are nothing entered, as in ask-secret.sh: exit 2, and nothing was sent' ($run.Code -eq 2 -and $run.Out -like '*Nothing was entered.*' -and (Get-Requests).Count -eq 0) "exit $($run.Code): $($run.Out); the requests are: $(Get-Requests)"
    Confirm-NothingSaved $file

    # Plain http from ::1 is taken, as the help says. Where the server listens on ::1 as well, the
    # request goes through it.
    if ($prefix6) {
        Clear-Requests
        $run = Invoke-WithSecret @('-Kind', 'token', '-Server', "http://[::1]:$port", '-OutFile', $file, '-StdIn') $goodToken
        $requests = Get-Requests
        Confirm-That 'plain http from ::1: exit 0, and exactly one request reached the server' ($run.Code -eq 0 -and $requests.Count -eq 1 -and $requests[0] -eq "GET /api/v1/products [Bearer $goodToken]") "exit $($run.Code): $($run.Out); the requests are: $($requests -join '; ')"
        Remove-Item -LiteralPath $file -Force

        $run = Invoke-WithSecret @('-Kind', 'token', '-Server', "http://[::1]:$closedPort", '-OutFile', $file, '-StdIn') $goodToken
        Confirm-That 'nothing answers on ::1: exit 4, and the address is said as it was given' ($run.Code -eq 4 -and $run.Out.Contains("nothing answers at [::1]:$closedPort")) "exit $($run.Code): $($run.Out)"
    } else {
        Write-Host '  ..    the server cannot listen on [::1] from here: a request through it is not tried' -ForegroundColor Yellow
    }
    Confirm-NothingSaved $file

    $run = Invoke-WithSecret @('-Kind', 'token', '-Server', $hsm, '-OutFile', $file, '-StdIn') $otherToken
    Confirm-That 'a token the server does not know: exit 3, and no file' ($run.Code -eq 3 -and $run.Out -like '*did not accept the token (HTTP 401)*') "exit $($run.Code): $($run.Out)"
    Confirm-NothingSaved $file

    $run = Invoke-WithSecret @('-Kind', 'token', '-Server', $hsm, '-OutFile', $file, '-StdIn') $forbiddenToken
    Confirm-That 'a token without the management API: exit 3' ($run.Code -eq 3 -and $run.Out -like '*HTTP 403*') "exit $($run.Code): $($run.Out)"
    Confirm-NothingSaved $file

    $run = Invoke-WithSecret @('-Kind', 'token', '-Server', "$hsm/broken", '-OutFile', $file, '-StdIn') $goodToken
    Confirm-That 'a server error: exit 4, could not be checked, and no file' ($run.Code -eq 4 -and $run.Out -like '*Could not check the token*HTTP 500*') "exit $($run.Code): $($run.Out)"
    Confirm-NothingSaved $file

    $run = Invoke-WithSecret @('-Kind', 'token', '-Server', "$hsm/nothing", '-OutFile', $file, '-StdIn') $goodToken
    Confirm-That 'no HSM at the address: exit 4, and the question whether it is' ($run.Code -eq 4 -and $run.Out -like '*Is that the address of the HSM server?*') "exit $($run.Code): $($run.Out)"

    Clear-Requests
    $run = Invoke-WithSecret @('-Kind', 'token', '-Server', "$hsm/elsewhere", '-OutFile', $file, '-StdIn') $goodToken
    # What a redirect points to is the server's to say, and is passed on to nobody: ask-secret.sh
    # says the same, and no more.
    Confirm-That 'a redirect: exit 4, and that the token stays here' ($run.Code -eq 4 -and $run.Out -like '*sends elsewhere (HTTP 302), and the token is not sent after a redirect*' -and $run.Out -notlike '*(HTTP 302, to *') "exit $($run.Code): $($run.Out)"
    $requests = Get-Requests
    Confirm-That 'the token was not sent after the redirect: one request, to the address given' ($requests.Count -eq 1 -and $requests[0] -eq "GET /elsewhere/api/v1/products [Bearer $goodToken]") "the requests are: $($requests -join '; ')"
    Confirm-NothingSaved $file

    $run = Invoke-WithSecret @('-Kind', 'token', '-Server', "http://127.0.0.1:$closedPort", '-OutFile', $file, '-StdIn') $goodToken
    Confirm-That 'nothing answers: exit 4, and so it says' ($run.Code -eq 4 -and $run.Out -like "*Could not check the token: nothing answers at 127.0.0.1:$closedPort*") "exit $($run.Code): $($run.Out)"
    Confirm-NothingSaved $file

    # The answer names the rule itself, and the keyboard layout: the value is typed hidden, and in
    # another layout its letters are not Latin, which nobody sees.
    $tokenRule = 'It has a character no token has (a token has Latin letters, digits and . _ ~ + / - alone, and = at its end). Check the keyboard layout, and copy the token alone.'
    Clear-Requests
    $run = Invoke-WithSecret @('-Kind', 'token', '-Server', $hsm, '-OutFile', $file, '-StdIn') 'has a space, and a quote"too'
    Confirm-That 'not a token: exit 2, the rule is named, and nothing was sent' ($run.Code -eq 2 -and $run.Out.Contains($tokenRule) -and (Get-Requests).Count -eq 0) "exit $($run.Code): $($run.Out); the requests are: $(Get-Requests)"
    Confirm-NothingSaved $file

    # Through a pipe the letters come as the code page of the console has them, as question marks
    # where it has none of them: the answer is one for every character no token has.
    Clear-Requests
    $run = Invoke-WithSecret @('-Kind', 'token', '-Server', $hsm, '-OutFile', $file, '-StdIn') $tokenInRussian
    Confirm-That 'typed with another keyboard layout: exit 2, the rule is named, and nothing was sent' ($run.Code -eq 2 -and $run.Out.Contains($tokenRule) -and (Get-Requests).Count -eq 0) "exit $($run.Code): $($run.Out); the requests are: $(Get-Requests)"
    Confirm-NothingSaved $file

    $run = Invoke-WithSecret @('-Kind', 'token', '-Server', $hsm, '-OutFile', $file, '-StdIn') ''
    Confirm-That 'nothing entered: exit 2' ($run.Code -eq 2 -and $run.Out -like '*Nothing was entered.*') "exit $($run.Code): $($run.Out)"
    Confirm-NothingSaved $file

    # A file that exists is somebody's: not replaced unasked, not even asked for.
    [IO.File]::WriteAllText($file, 'the file of somebody else')
    Clear-Requests
    $run = Invoke-WithSecret @('-Kind', 'token', '-Server', $hsm, '-OutFile', $file, '-StdIn') $goodToken
    Confirm-That 'a file that exists: exit 5, before anything is asked or sent' ($run.Code -eq 5 -and $run.Out -like "*$file exists already*To replace it, add -Force*" -and (Get-Requests).Count -eq 0) "exit $($run.Code): $($run.Out); the requests are: $(Get-Requests)"
    Confirm-That 'the file is still the other one' ([IO.File]::ReadAllText($file) -eq 'the file of somebody else') 'it is not'

    $run = Invoke-WithSecret @('-Kind', 'token', '-Server', $hsm, '-OutFile', $file, '-StdIn', '-Force') $goodToken
    Confirm-That 'with -Force the file is replaced: exit 0' ($run.Code -eq 0) "exit $($run.Code): $($run.Out)"
    Confirm-SavedFile $file "Authorization: Bearer $goodToken`n"

    # A hard link of the same name: the file is replaced, and what the link led to is not written
    # through. (Confirm-SavedFile would see the other name as left next to it.)
    [IO.File]::WriteAllText($file, 'the old token')
    $otherName = Join-Path (Split-Path -Parent $file) 'other-name.header'
    $null = New-Item -ItemType HardLink -Path $otherName -Target $file
    $run = Invoke-WithSecret @('-Kind', 'token', '-Server', $hsm, '-OutFile', $file, '-StdIn', '-Force') $goodToken
    Confirm-That 'a hard link of the same name, with -Force: exit 0, and the name holds the new file' ($run.Code -eq 0 -and [IO.File]::ReadAllText($file) -eq "Authorization: Bearer $goodToken`n") "exit $($run.Code): $($run.Out); it is [$([IO.File]::ReadAllText($file))]"
    Confirm-That 'what the link led to is not written through: the other name still holds the old file' ([IO.File]::ReadAllText($otherName) -eq 'the old token') "it is [$([IO.File]::ReadAllText($otherName))]"
    Confirm-That 'the new file is private, as every file of the helper is' ((Get-AccessOf $file) -eq $expectedAccess) "access is $(Get-AccessOf $file)"
    Remove-Item -LiteralPath $otherName -Force

    # What is there is moved aside first, and comes back when the new file cannot go in its place.
    # A file that is open in another program cannot be moved: with -Force the run ends with exit
    # 5, the file is as it was, and nothing is left next to it.
    [IO.File]::WriteAllText($file, 'the file of somebody else')
    $held = [IO.File]::Open($file, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        $run = Invoke-WithSecret @('-Kind', 'token', '-Server', $hsm, '-OutFile', $file, '-StdIn', '-Force') $goodToken
    } finally {
        $held.Dispose()
    }
    Confirm-That 'a file open in another program, with -Force: exit 5, and it is still the other one' ($run.Code -eq 5 -and $run.Out -like "*$file cannot be saved*" -and [IO.File]::ReadAllText($file) -eq 'the file of somebody else') "exit $($run.Code): $($run.Out); it is [$([IO.File]::ReadAllText($file))]"
    $others = @(Get-ChildItem -LiteralPath (Split-Path -Parent $file) -Force | Where-Object { $_.FullName -ne $file })
    Confirm-That 'nothing is left next to it' ($others.Count -eq 0) "there are: $(($others | ForEach-Object { $_.Name }) -join ', ')"

    # --- A file that appears while the token is typed ---------------------------------------------------------------

    Write-Host "`nA file that appears while the token is typed"

    # The check before the value is typed finds nothing at the path. A second window, open at the
    # same time, saves while this one waits for the person: the server of the test plays that run,
    # and the file is there by the time the helper saves. What is there is somebody's, and stays.
    $run = Invoke-WithSecret @('-Kind', 'token', '-Server', $hsm, '-OutFile', $meanwhileFile, '-StdIn') $appearingToken
    $appeared = (Test-IsThere $meanwhileFile) -and [IO.File]::ReadAllText($meanwhileFile) -eq 'the file of another run'
    Confirm-That 'a file that appeared while the token was typed: exit 5, and it is not replaced' ($run.Code -eq 5 -and $run.Out.Contains("$meanwhileFile exists already. To replace it, add -Force.") -and $appeared) "exit $($run.Code): $($run.Out); it is [$(if (Test-IsThere $meanwhileFile) { [IO.File]::ReadAllText($meanwhileFile) })]"
    $others = @(Get-ChildItem -LiteralPath $meanwhileFolder -Force | Where-Object { $_.FullName -ne $meanwhileFile })
    Confirm-That 'nothing is left next to it' ($others.Count -eq 0) "there are: $(($others | ForEach-Object { $_.Name }) -join ', ')"

    Remove-Item -LiteralPath $meanwhileFile -Force
    $run = Invoke-WithSecret @('-Kind', 'token', '-Server', $hsm, '-OutFile', $meanwhileFile, '-StdIn', '-Force') $appearingToken
    Confirm-That 'with -Force the file that appeared is replaced: exit 0' ($run.Code -eq 0) "exit $($run.Code): $($run.Out)"
    Confirm-SavedFile $meanwhileFile "Authorization: Bearer $appearingToken`n"
    Remove-Item -LiteralPath $meanwhileFile -Force

    # A link to a folder stands at the path by then: the file is not moved into that folder.
    # Without -Force it is a file that is there; with it, a folder. (A link is removed alone:
    # Remove-Item would ask about what it leads to.)
    $run = Invoke-WithSecret @('-Kind', 'token', '-Server', $hsm, '-OutFile', $meanwhileFile, '-StdIn') $linkToken
    $inTheFolder = @(Get-ChildItem -LiteralPath $decoy -Force | ForEach-Object { $_.Name }) -join ', '
    Confirm-That 'a link to a folder that appeared, without -Force: exit 5, and nothing entered the folder' ($run.Code -eq 5 -and $run.Out.Contains("$meanwhileFile exists already") -and -not $run.Out.Contains('Saved') -and (Test-IsThere $meanwhileFile) -and $inTheFolder -eq '') "exit $($run.Code): $($run.Out); the folder holds: $inTheFolder"
    Remove-Link $meanwhileFile
    $run = Invoke-WithSecret @('-Kind', 'token', '-Server', $hsm, '-OutFile', $meanwhileFile, '-StdIn', '-Force') $linkToken
    $inTheFolder = @(Get-ChildItem -LiteralPath $decoy -Force | ForEach-Object { $_.Name }) -join ', '
    Confirm-That 'a link to a folder that appeared, with -Force: exit 5, a folder is not replaced, and nothing entered it' ($run.Code -eq 5 -and $run.Out.Contains("$meanwhileFile is a folder.") -and (Test-IsThere $meanwhileFile) -and $inTheFolder -eq '') "exit $($run.Code): $($run.Out); the folder holds: $inTheFolder"
    Remove-Link $meanwhileFile

    # A link of the way that is turned elsewhere while the value is typed, into a repository: the
    # folder is looked at where it leads again before the save. The server of the test turns it.
    New-TestJunction $switchLink (Join-Path $root 'outside')
    $switchFile = Join-Path $switchLink 'hsm-auth.header'
    $run = Invoke-WithSecret @('-Kind', 'token', '-Server', $hsm, '-OutFile', $switchFile, '-StdIn') $switchingToken
    $inTheFolder = @(Get-ChildItem -LiteralPath $switchTo -Force | ForEach-Object { $_.Name }) -join ', '
    Confirm-That 'a link of the way turned into a repository while the token was typed: exit 5, and nothing was saved' ($run.Code -eq 5 -and $run.Out.Contains("$switchFile is inside a repository ($dotfiles)") -and -not $run.Out.Contains('Saved') -and $inTheFolder -eq '') "exit $($run.Code): $($run.Out); the folder holds: $inTheFolder"
    Remove-Link $switchLink

    # --- A bot token ----------------------------------------------------------------------------------------------

    Write-Host "`nA bot token"

    Clear-Requests
    $run = Invoke-WithSecret @('-Kind', 'bot-token', '-OutFile', $botFile, '-StdIn') $botGood $telegram
    Confirm-That 'a bot token Telegram knows: exit 0' ($run.Code -eq 0) "exit $($run.Code): $($run.Out) $($run.Err)"
    Confirm-That 'it names the bot getMe answered' ($run.Out -like '*the bot is @hsm_test_bot*' -and $run.Out -like "*Saved $botFile*: bot @hsm_test_bot, token of $($botGood.Length) characters*") $run.Out
    $requests = Get-Requests
    Confirm-That 'one request reached Telegram, getMe of the token, with no header' ($requests.Count -eq 1 -and $requests[0] -eq "GET /bot$botGood/getMe []") "the requests are: $($requests -join '; ')"
    Confirm-SavedFile $botFile ('{"botName":"hsm_test_bot","botToken":"' + $botGood + '"}' + "`n")
    Confirm-That 'the prompt names the address of this machine, as not Telegram' ($run.Out.Contains("It is checked with getMe at $hsm, and not with Telegram, then saved to $botFile") -and $run.Out.Contains("Checking the token with getMe at $hsm ...")) $run.Out

    $run = Invoke-WithSecret @('-Kind', 'bot-token', '-OutFile', $botFile, '-StdIn', '-Force') $botOther $telegram
    Confirm-That 'a token Telegram does not know: exit 3, and the file is not replaced' ($run.Code -eq 3 -and $run.Out -like '*Telegram did not accept the bot token (HTTP 401)*') "exit $($run.Code): $($run.Out)"
    Confirm-That 'the file still holds the first token' ([IO.File]::ReadAllText($botFile) -eq ('{"botName":"hsm_test_bot","botToken":"' + $botGood + '"}' + "`n")) 'it is not'

    # ok false is a refusal of the token with 401 and 404 alone. It comes with 429 and a 5xx as
    # well: Telegram did not judge the token then, and to copy it again, as exit code 3 says, would
    # be for nothing.
    $run = Invoke-WithSecret @('-Kind', 'bot-token', '-OutFile', $botOtherFile, '-StdIn') $botNoVerdict $telegram
    Confirm-That 'ok false on HTTP 200: exit 4, could not be checked, and with no advice to try again' ($run.Code -eq 4 -and $run.Out -like '*Could not check the token: Telegram answered HTTP 200 without judging the token.*' -and $run.Out -notlike '*Try again*') "exit $($run.Code): $($run.Out)"
    Confirm-NothingSaved $botOtherFile

    $run = Invoke-WithSecret @('-Kind', 'bot-token', '-OutFile', $botOtherFile, '-StdIn') $botBusy $telegram
    Confirm-That 'ok false on HTTP 429: exit 4, could not be checked, and to try again' ($run.Code -eq 4 -and $run.Out -like '*Could not check the token: Telegram answered HTTP 429 without judging the token. Try again in a minute.*' -and $run.Out -notlike '*did not accept*') "exit $($run.Code): $($run.Out)"
    Confirm-NothingSaved $botOtherFile

    $run = Invoke-WithSecret @('-Kind', 'bot-token', '-OutFile', $botOtherFile, '-StdIn') $botDown $telegram
    Confirm-That 'ok false on HTTP 503: exit 4, could not be checked, and to try again' ($run.Code -eq 4 -and $run.Out -like '*Could not check the token: Telegram answered HTTP 503 without judging the token. Try again in a minute.*') "exit $($run.Code): $($run.Out)"
    Confirm-NothingSaved $botOtherFile

    $run = Invoke-WithSecret @('-Kind', 'bot-token', '-OutFile', $botOtherFile, '-StdIn') $botGone $telegram
    Confirm-That 'ok false on HTTP 404: exit 3, for Telegram refused the token' ($run.Code -eq 3 -and $run.Out -like '*Telegram did not accept the bot token (HTTP 404)*') "exit $($run.Code): $($run.Out)"
    Confirm-NothingSaved $botOtherFile

    # The same for a bot token: the address is of this machine here, and the request goes there.
    Clear-Requests
    $run = Invoke-WithSecret @('-Kind', 'bot-token', '-OutFile', $botOtherFile, '-StdIn') $botBusy ($telegram + $proxy)
    $requests = Get-Requests
    Confirm-That 'a proxy in the environment, a bot token: the request reached this machine all the same' ($run.Code -eq 4 -and $requests.Count -eq 1 -and $requests[0] -eq "GET /bot$botBusy/getMe []") "exit $($run.Code): $($run.Out); the requests are: $($requests -join '; ')"

    $run = Invoke-WithSecret @('-Kind', 'bot-token', '-OutFile', $botOtherFile, '-StdIn') $botNoName $telegram
    Confirm-That 'no username in the answer: exit 4, could not be checked' ($run.Code -eq 4 -and $run.Out -like "*Telegram answered HTTP 200 without the bot's username*") "exit $($run.Code): $($run.Out)"

    $botTokenRule = 'A bot token is two parts with a colon between, as @BotFather shows it: 123456789:AA... The first part is digits, the second Latin letters, digits, _ and -. Check the keyboard layout, and copy the token alone, without a space or a line break.'
    Clear-Requests
    $run = Invoke-WithSecret @('-Kind', 'bot-token', '-OutFile', $botOtherFile, '-StdIn') '1234567890 has a space'
    Confirm-That 'not a bot token: exit 2, the rule is named, and nothing was sent' ($run.Code -eq 2 -and $run.Out.Contains($botTokenRule) -and (Get-Requests).Count -eq 0) "exit $($run.Code): $($run.Out); the requests are: $(Get-Requests)"
    Confirm-NothingSaved $botOtherFile

    Clear-Requests
    $run = Invoke-WithSecret @('-Kind', 'bot-token', '-OutFile', $botOtherFile, '-StdIn') $botInRussian
    Confirm-That 'a bot token typed with another keyboard layout: exit 2, the rule is named, and nothing was sent' ($run.Code -eq 2 -and $run.Out.Contains($botTokenRule) -and (Get-Requests).Count -eq 0) "exit $($run.Code): $($run.Out); the requests are: $(Get-Requests)"
    Confirm-NothingSaved $botOtherFile

    # With Telegram itself, the prompt says so and names no other address. Nothing is sent: the
    # value is no token.
    $run = Invoke-WithSecret @('-Kind', 'bot-token', '-OutFile', $botOtherFile, '-StdIn') '1234567890 has a space'
    Confirm-That 'with Telegram itself the prompt says so, and names no other address' ($run.Code -eq 2 -and $run.Out.Contains("It is checked with Telegram getMe, then saved to $botOtherFile") -and -not ($run.Out -match 'not with Telegram|getMe at') -and (Get-Requests).Count -eq 0) "exit $($run.Code): $($run.Out); the requests are: $(Get-Requests)"

    # The certificate of Telegram is checked always: the option that skips the check is for the
    # server of a self-signed HSM alone, and is refused before the token is read.
    Clear-Requests
    $run = Invoke-WithSecret @('-Kind', 'bot-token', '-OutFile', $botOtherFile, '-StdIn', '-SkipCertificateCheck') $botGood $telegram
    Confirm-That '-SkipCertificateCheck for a bot token: exit 1, before the token is read or sent' ($run.Code -eq 1 -and $run.Out -like '*Kind bot-token takes no -SkipCertificateCheck*' -and (Get-Requests).Count -eq 0) "exit $($run.Code): $($run.Out); the requests are: $(Get-Requests)"
    Confirm-NothingSaved $botOtherFile

    $unreachable = @{ HSM_ASK_SECRET_TELEGRAM_API = "http://127.0.0.1:$closedPort" }
    $run = Invoke-WithSecret @('-Kind', 'bot-token', '-OutFile', $botOtherFile, '-StdIn') $botGood $unreachable
    Confirm-That 'Telegram not reached: exit 4, and where to set the bot instead' ($run.Code -eq 4 -and $run.Out -like "*Could not check the token: nothing answers at 127.0.0.1:$closedPort*" -and $run.Out -like '*set the bot in the web UI*') "exit $($run.Code): $($run.Out)"
    Confirm-NothingSaved $botOtherFile

    # Where getMe is asked instead of Telegram is for the helper's own tests: an address of this
    # machine alone. Anywhere else it is refused: the environment is the agent's to set, and a bot
    # token is the person's to give to Telegram.
    Clear-Requests
    $elsewhere = @{ HSM_ASK_SECRET_TELEGRAM_API = 'https://attacker.example' }
    $run = Invoke-WithSecret @('-Kind', 'bot-token', '-OutFile', $botOtherFile, '-StdIn') $botGood $elsewhere
    Confirm-That 'HSM_ASK_SECRET_TELEGRAM_API with another machine: exit 1, and nothing was sent' ($run.Code -eq 1 -and $run.Out -like '*HSM_ASK_SECRET_TELEGRAM_API must be an address of this machine*' -and (Get-Requests).Count -eq 0) "exit $($run.Code): $($run.Out); the requests are: $(Get-Requests)"
    Confirm-NothingSaved $botOtherFile

    # --- Where the file goes --------------------------------------------------------------------------------------

    Write-Host "`nWhere the file goes"

    $homeOfTheTest = Join-Path $root 'home'
    $null = New-Item -ItemType Directory -Path $homeOfTheTest
    $profile = @{ USERPROFILE = $homeOfTheTest }
    $defaultFile = Join-Path $homeOfTheTest '.hsm\hsm-auth.header'

    $run = Invoke-WithSecret @('-Kind', 'token', '-Server', $hsm, '-StdIn') $goodToken $profile
    Confirm-That 'without -OutFile: %USERPROFILE%\.hsm, made there and then' ($run.Code -eq 0 -and $run.Out -like "*Saved $defaultFile*") "exit $($run.Code): $($run.Out)"
    Confirm-SavedFile $defaultFile "Authorization: Bearer $goodToken`n"
    Confirm-That 'the folder .hsm is private too' ((Get-AccessOf (Split-Path -Parent $defaultFile)) -eq $expectedAccess) "access is $(Get-AccessOf (Split-Path -Parent $defaultFile))"

    $run = Invoke-WithSecret @('-Kind', 'bot-token', '-StdIn') $botGood ($profile + $telegram)
    Confirm-That 'a bot token goes to %USERPROFILE%\.hsm\telegram-bot.json' ($run.Code -eq 0 -and $run.Out -like "*Saved $(Join-Path $homeOfTheTest '.hsm\telegram-bot.json')*") "exit $($run.Code): $($run.Out)"

    # A clone keeps a .git folder, a work tree and a submodule a .git file.
    $null = New-Item -ItemType Directory -Path (Join-Path $root 'repo\.git'), (Join-Path $root 'work tree')
    [IO.File]::WriteAllText((Join-Path $root 'work tree\.git'), "gitdir: $(Join-Path $root 'repo\.git')")
    foreach ($repository in 'repo', 'work tree') {
        $inside = Join-Path $root "$repository\deep\hsm-auth.header"
        $run = Invoke-Helper @('-Kind', 'token', '-Server', $hsm, '-OutFile', $inside, '-DryRun') $null
        Confirm-That "a file in a ${repository}: exit 5, before anything is asked" ($run.Code -eq 5 -and $run.Out -like "*$inside is inside a repository ($(Join-Path $root $repository))*") "exit $($run.Code): $($run.Out)"
        Confirm-That "nothing was made under the ${repository}" (-not (Test-IsThere (Join-Path $root "$repository\deep"))) 'a folder was made'
    }

    # A path that ends in a backslash names a folder: not a file to save to, and in the command of
    # the window the backslash would end the quotes of the argument.
    $withSlash = Join-Path $root 'with-slash\'
    $run = Invoke-Helper @('-Kind', 'token', '-Server', $hsm, '-OutFile', $withSlash, '-DryRun') $null
    Confirm-That 'an -OutFile that ends in a backslash: exit 5, before anything is asked' ($run.Code -eq 5 -and $run.Out.Contains("$withSlash names a folder, not a file")) "exit $($run.Code): $($run.Out)"
    Confirm-That 'nothing was made of it' (-not (Test-IsThere (Join-Path $root 'with-slash'))) 'a folder was made'

    # A file where a folder is needed: it cannot be made one, and that is said before anything is
    # asked, as ask-secret.sh says it.
    $plain = Join-Path $root 'plain'
    [IO.File]::WriteAllText($plain, 'x')
    $run = Invoke-Helper @('-Kind', 'token', '-Server', $hsm, '-OutFile', (Join-Path $plain 'hsm-auth.header'), '-DryRun') $null
    Confirm-That 'a file where a folder is needed: exit 5, before anything is asked' ($run.Code -eq 5 -and $run.Out.Contains("$plain cannot be reached (something that is no folder is in its way, or it leads through more than 64 links).")) "exit $($run.Code): $($run.Out)"

    # A link of the way takes the file into another folder, where a repository can be (a folder of
    # dot files kept by stow, for one). The repository is looked for there, through more than one
    # link, and where the folder is not there yet. A link out of a repository leads out of it.
    # (The folders were made before the server started: it turns a link of theirs.)
    $notesLink = Join-Path $root 'notes'
    $againLink = Join-Path $root 'again'
    $outLink = Join-Path $root 'repo\link'
    New-TestJunction $notesLink (Join-Path $dotfiles 'notes')
    New-TestJunction $againLink $notesLink
    New-TestJunction $outLink (Join-Path $root 'outside')
    foreach ($link in $notesLink, $againLink) {
        foreach ($leaf in 'hsm-auth.header', 'new\hsm-auth.header') {
            $inside = Join-Path $link $leaf
            $run = Invoke-Helper @('-Kind', 'token', '-Server', $hsm, '-OutFile', $inside, '-DryRun') $null
            Confirm-That "a file in a folder a link of the way leads to, in a repository: exit 5, before anything is asked" ($run.Code -eq 5 -and $run.Out.Contains("$inside is inside a repository ($dotfiles)")) "exit $($run.Code): $($run.Out)"
        }
    }
    Confirm-That 'nothing was made under the link' (-not (Test-IsThere (Join-Path $notesLink 'new'))) 'a folder was made'
    $run = Invoke-Helper @('-Kind', 'token', '-Server', $hsm, '-OutFile', (Join-Path $outLink 'hsm-auth.header'), '-DryRun') $null
    Confirm-That 'a link out of a repository: exit 0, and the file would be where the link leads' ($run.Code -eq 0 -and $run.Out.Contains("Save to:     $(Join-Path $outLink 'hsm-auth.header')")) "exit $($run.Code): $($run.Out)"

    # A symbolic link that names its target as the way from its own folder, where one can be made
    # (the administrator can). What cmd says of it is left in cmd: a refusal is no error here.
    $relative = Join-Path $root 'sym'
    $null = & $env:ComSpec /d /c "mklink /D `"$relative`" dotfiles\notes > nul 2>&1"
    if ($LASTEXITCODE -eq 0) {
        $script:links.Add($relative)
        $inside = Join-Path $relative 'hsm-auth.header'
        $run = Invoke-Helper @('-Kind', 'token', '-Server', $hsm, '-OutFile', $inside, '-DryRun') $null
        Confirm-That 'a file in a folder a relative symbolic link leads to, in a repository: exit 5' ($run.Code -eq 5 -and $run.Out.Contains("$inside is inside a repository ($dotfiles)")) "exit $($run.Code): $($run.Out)"
    } else {
        Write-Host '  ..    a symbolic link cannot be made from here: a relative one is not tried' -ForegroundColor Yellow
    }

    # A link that leads to itself leads nowhere: the run ends, and makes nothing. (A junction is
    # made to a folder that is there: b is a folder until a leads to it.)
    $cycleA = Join-Path $root 'cycle\a'
    $cycleB = Join-Path $root 'cycle\b'
    $null = New-Item -ItemType Directory -Path $cycleB
    New-TestJunction $cycleA $cycleB
    [IO.Directory]::Delete($cycleB)
    New-TestJunction $cycleB $cycleA
    Clear-Requests
    $run = Invoke-WithSecret @('-Kind', 'token', '-Server', $hsm, '-OutFile', (Join-Path $cycleA 'hsm-auth.header'), '-StdIn') $goodToken
    Confirm-That 'a link that leads to itself: exit 5, and nothing was asked or sent' ($run.Code -eq 5 -and (Get-Requests).Count -eq 0) "exit $($run.Code): $($run.Out); the requests are: $(Get-Requests)"

    $cyrillic = Join-Path $root 'секреты с пробелом\токен.header'
    $run = Invoke-WithSecret @('-Kind', 'token', '-Server', $hsm, '-OutFile', $cyrillic, '-StdIn') $goodToken
    Confirm-That 'a path with spaces and letters outside ASCII: exit 0, and the path is read back as it is' ($run.Code -eq 0 -and $run.Out.Contains($cyrillic)) "exit $($run.Code): $($run.Out)"
    Confirm-SavedFile $cyrillic "Authorization: Bearer $goodToken`n"

    # --- A dry run, and no terminal ---------------------------------------------------------------------------------

    Write-Host "`nA dry run, and no terminal"

    $dryFile = Join-Path $root 'dry\hsm-auth.header'
    Clear-Requests
    $run = Invoke-Helper @('-Kind', 'token', '-Server', $hsm, '-OutFile', $dryFile, '-DryRun') $null
    Confirm-That 'a dry run: exit 0, and says what it would do' ($run.Code -eq 0 -and $run.Out -like '*Dry run: nothing is asked, sent or saved.*' -and $run.Out -like "*Check with:  GET $hsm/api/v1/products*" -and $run.Out -like "*Save to:     $dryFile*") "exit $($run.Code): $($run.Out)"
    Confirm-That 'nothing was asked, sent or saved' ((Get-Requests).Count -eq 0) "the requests are: $(Get-Requests)"
    Confirm-NothingSaved $dryFile

    # The window is opened with a command line of its own. It is run as it is, as a dry run: the
    # program twice on it, and Windows PowerShell runs it once more as a command, PowerShell 7
    # closes the window at once.
    $window = @($run.Out -split "`r?`n" | Where-Object { $_ -like "Typed into:  a window of this helper's own, opened with: *" }) -replace "^Typed into:  a window of this helper's own, opened with: ", ''
    if ($window.Count -eq 1) {
        Confirm-That 'the command of the window: the program, then the helper with its arguments and -Pause' ($window[0] -eq "`"$powerShell`" -NoProfile -ExecutionPolicy Bypass -File `"$helper`" -Kind `"token`" -Server `"$hsm`" -OutFile `"$dryFile`" -Pause") "it is: $($window[0])"
        $again = Invoke-CommandLine ($window[0] -replace ' -Pause$', ' -DryRun')
        Confirm-That 'run as it is, the command of the window runs the helper' ($again.Code -eq 0 -and $again.Out -like '*Dry run: nothing is asked, sent or saved.*') "exit $($again.Code): $($again.Out) $($again.Err)"
    } else {
        Write-Host '  ..    no window can be shown from here: the command of the window is not run' -ForegroundColor Yellow
    }

    $run = Invoke-Helper @('-Kind', 'token', '-Server', $hsm, '-OutFile', $dryFile, '-DryRun', '-StdIn') $null
    Confirm-That 'a dry run with -StdIn says that the value would be read from standard input' ($run.Code -eq 0 -and $run.Out -like "*Typed into:  standard input*") "exit $($run.Code): $($run.Out)"

    $run = Invoke-Helper @('-Kind', 'token', '-Server', $hsm, '-OutFile', $dryFile, '-DryRun', '-NoWindow') $null
    Confirm-That 'a dry run with -NoWindow says that nothing can be typed, and the exit code' ($run.Code -eq 0 -and $run.Out -like '*Typed into:  nowhere:*exit code 6*') "exit $($run.Code): $($run.Out)"

    $run = Invoke-Helper @('-Kind', 'token', '-Server', $hsm, '-OutFile', $dryFile, '-DryRun', '-SkipCertificateCheck') $null
    Confirm-That 'a dry run says that the certificate would not be checked' ($run.Code -eq 0 -and $run.Out -like '*certificate of the server would not be checked*') "exit $($run.Code): $($run.Out)"

    # Plain http from ::1 is taken, and the address is said as it was given: Windows PowerShell
    # writes an address of IPv6 out in full. (Brackets are a pattern of -like: the answer is
    # searched as it is.)
    $run = Invoke-Helper @('-Kind', 'token', '-Server', 'http://[::1]:8080', '-OutFile', $dryFile, '-DryRun') $null
    Confirm-That 'plain http from ::1: exit 0, and the address as it was given' ($run.Code -eq 0 -and $run.Out.Contains('Check with:  GET http://[::1]:8080/api/v1/products')) "exit $($run.Code): $($run.Out)"

    $run = Invoke-Helper @('-Kind', 'token', '-Server', 'http://[2001:db8::1]:8080', '-OutFile', $dryFile, '-DryRun') $null
    Confirm-That 'plain http from another address of IPv6: exit 1, the token would travel in clear' ($run.Code -eq 1 -and $run.Out -like '*Plain http:// is taken from localhost*') "exit $($run.Code): $($run.Out)"

    # A name is the same in any case, as ask-secret.sh and the DNS read it. (The address is
    # written out in lower case here: [Uri] normalizes the host.)
    $run = Invoke-Helper @('-Kind', 'token', '-Server', 'http://LocalHost:8080', '-OutFile', $dryFile, '-DryRun') $null
    Confirm-That 'plain http from localhost in another case: exit 0' ($run.Code -eq 0 -and $run.Out.Contains('Check with:  GET http://localhost:8080/api/v1/products')) "exit $($run.Code): $($run.Out)"

    $run = Invoke-Helper @('-Kind', 'token', '-Server', $hsm, '-OutFile', $file, '-DryRun') $null
    Confirm-That 'a dry run with a file that exists: exit 5' ($run.Code -eq 5 -and $run.Out -like '*exists already*') "exit $($run.Code): $($run.Out)"

    # No terminal to type into: the command for a terminal of the user's own, and nothing else. Its
    # path has a $, which cmd reads as it is. The file of the window (-ResultFile) is not in it.
    Clear-Requests
    $typedFile = Join-Path $root 'typed $name\hsm-auth.header'
    $run = Invoke-Helper @('-Kind', 'token', '-Server', $hsm, '-OutFile', $typedFile, '-ResultFile', $resultFile, '-NoWindow') $null
    Confirm-That 'no terminal, -NoWindow: exit 6, and the command for a terminal' ($run.Code -eq 6 -and $run.Out -like '*no terminal here to type into*' -and $run.Out -like "*-File `"$helper`" -Kind `"token`" -Server `"$hsm`" -OutFile `"$typedFile`"*") "exit $($run.Code): $($run.Out)"
    Confirm-That 'the command carries neither -NoWindow, -StdIn, -ResultFile nor -Pause' (-not ($run.Out -match '-NoWindow|-StdIn|-ResultFile|-Pause')) $run.Out
    Confirm-That 'nothing was asked or sent' ((Get-Requests).Count -eq 0) "the requests are: $(Get-Requests)"
    Confirm-NothingSaved $typedFile
    Confirm-NothingSaved $resultFile
    $printed = (@($run.Out -split "`r?`n" | Where-Object { $_ })[-1]).TrimStart()
    $again = Invoke-CommandLine ($printed + ' -DryRun')
    Confirm-That 'cmd runs the command as it is printed' ($again.Code -eq 0 -and $again.Out -like '*Dry run: nothing is asked, sent or saved.*') "exit $($again.Code): $($again.Out) $($again.Err)"

    # A relative -OutFile goes into the command as it was resolved, from the folder the helper ran
    # in: the user runs the command from a folder of their own, and the agent waits for the file
    # where it was resolved. A run that only prints the command makes nothing.
    $relativeFolder = Join-Path $root 'relative'
    $null = New-Item -ItemType Directory -Path $relativeFolder
    $relativeFile = Join-Path $relativeFolder 'typed\hsm-auth.header'
    Clear-Requests
    $run = Invoke-Helper @('-Kind', 'token', '-Server', $hsm, '-OutFile', 'typed\hsm-auth.header', '-NoWindow') $null -WorkingDirectory $relativeFolder
    Confirm-That 'a relative -OutFile, no terminal: exit 6, and the command names the file as it was resolved' ($run.Code -eq 6 -and $run.Out.Contains("-File `"$helper`" -Kind `"token`" -Server `"$hsm`" -OutFile `"$relativeFile`"")) "exit $($run.Code): $($run.Out)"
    Confirm-That 'nothing was asked or sent' ((Get-Requests).Count -eq 0) "the requests are: $(Get-Requests)"
    Confirm-That 'nothing was made by the run that only prints the command' (-not (Test-IsThere (Join-Path $relativeFolder 'typed'))) 'a folder was made'
    $printed = (@($run.Out -split "`r?`n" | Where-Object { $_ })[-1]).TrimStart()
    $again = Invoke-CommandLine ($printed + ' -DryRun') $root
    Confirm-That 'cmd runs the command as it is printed, from another folder: the same file' ($again.Code -eq 0 -and $again.Out.Contains("Save to:     $relativeFile")) "exit $($again.Code): $($again.Out) $($again.Err)"

    # The address goes into the command as it was taken, not as it was given. [Uri] reads a
    # backslash in the path as a slash, and under Windows a backslash before the closing quote
    # ends the quotes around an argument of a command line: given raw, it took the arguments that
    # followed, and with them the pause of the helper in the window.
    Clear-Requests
    $run = Invoke-Helper @('-Kind', 'token', '-Server', "$hsm/x\", '-OutFile', $dryFile, '-NoWindow') $null
    Confirm-That 'an address with a backslash in its path, no terminal: exit 6, and the command names the address as it was taken' ($run.Code -eq 6 -and $run.Out.Contains("-Server `"$hsm/x`" -OutFile `"$dryFile`"") -and -not $run.Out.Contains("$hsm/x\")) "exit $($run.Code): $($run.Out)"
    Confirm-That 'nothing was asked or sent' ((Get-Requests).Count -eq 0) "the requests are: $(Get-Requests)"
    $printed = (@($run.Out -split "`r?`n" | Where-Object { $_ })[-1]).TrimStart()
    $again = Invoke-CommandLine ($printed + ' -DryRun') $root
    Confirm-That 'cmd runs the command as it is printed: nothing after -Server is swallowed' ($again.Code -eq 0 -and $again.Out.Contains("Check with:  GET $hsm/x/api/v1/products") -and $again.Out.Contains("Save to:     $dryFile")) "exit $($again.Code): $($again.Out) $($again.Err)"

    # An address with a slash at its end goes into the command as it was taken, as ask-secret.sh
    # names it.
    $run = Invoke-Helper @('-Kind', 'token', '-Server', "$hsm/", '-OutFile', $dryFile, '-NoWindow') $null
    Confirm-That 'an address with a slash at its end, no terminal: exit 6, and the command names the address as it was taken' ($run.Code -eq 6 -and $run.Out.Contains("-Server `"$hsm`" -OutFile `"$dryFile`"") -and -not $run.Out.Contains("$hsm/`"")) "exit $($run.Code): $($run.Out)"

    # --- What the window's helper says ------------------------------------------------------------------------------

    Write-Host "`nWhat the window's helper says"

    # The helper that opens a window gives the one in the window a file (-ResultFile) and prints
    # its last line when the window closed: the window is gone by then, and with it the reason of a
    # failure. The helper of the window runs here with -StdIn: a window needs a person at the
    # keyboard. The file is made by the helper itself, in a folder that is there, as %TEMP% is.
    $null = New-Item -ItemType Directory -Path (Split-Path -Parent $resultFile) -Force
    Remove-Item -LiteralPath $resultFile, $file -Force -ErrorAction SilentlyContinue
    Clear-Requests
    $run = Invoke-WithSecret @('-Kind', 'token', '-Server', "$hsm/nothing", '-OutFile', $file, '-StdIn', '-ResultFile', $resultFile) $goodToken
    $reason = "Could not check the token: there is no $hsm/nothing/api/v1/products (HTTP 404). Is that the address of the HSM server?"
    $said = if (Test-IsThere $resultFile) { @(Get-Content -LiteralPath $resultFile) } else { @() }
    Confirm-That 'a token that could not be checked: exit 4, and the reason is the last line of the file' ($run.Code -eq 4 -and $said.Count -gt 0 -and $said[$said.Count - 1] -eq $reason) "exit $($run.Code): $($run.Out); the file says: $($said -join ' | ')"
    # What is typed is not said: the file is the answer without the prompt of the input.
    $fileText = if (Test-IsThere $resultFile) { [IO.File]::ReadAllText($resultFile) } else { '' }
    Confirm-That 'the file holds what the helper said, line for line, and nothing else' ($run.Out.Replace("`r`n", "`n").Replace("`nToken: ", "`n") -eq $fileText) "the answer is [$($run.Out -replace "`r", '\r' -replace "`n", '\n')], the file [$($fileText -replace "`n", '\n')]"
    Confirm-That 'only the user account, SYSTEM and Administrators can read it' ((Test-IsThere $resultFile) -and (Get-AccessOf $resultFile) -eq $expectedAccess) "access is $(if (Test-IsThere $resultFile) { Get-AccessOf $resultFile })"
    $others = @(Get-ChildItem -LiteralPath (Split-Path -Parent $resultFile) -Force | Where-Object { $_.FullName -ne $resultFile })
    Confirm-That 'nothing is left next to it' ($others.Count -eq 0) "there are: $(($others | ForEach-Object { $_.Name }) -join ', ')"

    Remove-Item -LiteralPath $resultFile, $file -Force -ErrorAction SilentlyContinue
    Clear-Requests
    $run = Invoke-WithSecret @('-Kind', 'token', '-Server', $hsm, '-OutFile', $file, '-StdIn', '-ResultFile', $resultFile) $goodToken
    $said = if (Test-IsThere $resultFile) { @(Get-Content -LiteralPath $resultFile) } else { @() }
    Confirm-That 'a token accepted: exit 0, and the last line of the file says what was saved' ($run.Code -eq 0 -and $said.Count -gt 0 -and $said[$said.Count - 1] -eq "Saved $file`: personal token, $($goodToken.Length) characters, access: your user account, SYSTEM and Administrators.") "exit $($run.Code): $($run.Out); the file says: $($said -join ' | ')"

    # Its last line is printed by the helper that opened the window: never a file that can hold
    # the token.
    Remove-Item -LiteralPath $resultFile, $file -Force -ErrorAction SilentlyContinue
    Clear-Requests
    $run = Invoke-WithSecret @('-Kind', 'token', '-Server', $hsm, '-OutFile', $file, '-StdIn', '-ResultFile', $file) $goodToken
    Confirm-That 'a result file that is the file of the token: exit 1, before anything is read or sent' ($run.Code -eq 1 -and $run.Out -like '*-ResultFile must be another file than the one the token is saved to*' -and (Get-Requests).Count -eq 0) "exit $($run.Code): $($run.Out); the requests are: $(Get-Requests)"
    Confirm-NothingSaved $file

    # A file that is there is somebody's: not written into, and the run goes on all the same.
    [IO.File]::WriteAllText($resultFile, 'the file of somebody else')
    $run = Invoke-WithSecret @('-Kind', 'token', '-Server', $hsm, '-OutFile', $file, '-StdIn', '-ResultFile', $resultFile) $goodToken
    Confirm-That 'a result file that is there already is not written into: exit 0 all the same' ($run.Code -eq 0 -and (Test-IsThere $resultFile) -and [IO.File]::ReadAllText($resultFile) -eq 'the file of somebody else') "exit $($run.Code): $($run.Out); the file says: $(if (Test-IsThere $resultFile) { [IO.File]::ReadAllText($resultFile) })"
    Remove-Item -LiteralPath $resultFile, $file -Force

    $run = Invoke-Helper @('-Kind', 'token', '-Server', $hsm, '-OutFile', $dryFile, '-DryRun', '-ResultFile', $resultFile) $null
    Confirm-That 'a dry run with -ResultFile saves nothing: no file' ($run.Code -eq 0 -and -not (Test-IsThere $resultFile)) "exit $($run.Code): $($run.Out)"

    # When the run of the agent that opened the window is cut off, nobody reads the result file:
    # the helper of the window removes it itself once the one that started it is gone. The helper
    # is started here by a shell that leaves at once.
    Remove-Item -LiteralPath $resultFile, $file -Force -ErrorAction SilentlyContinue
    $inputFile = Join-Path $root 'value.txt'
    $launcher = Join-Path $root 'launch.ps1'
    $answerFile = Join-Path $root 'launched.txt'
    [IO.File]::WriteAllText($inputFile, "$goodToken`n")
    $arguments = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $helper, '-Kind', 'token', '-Server', $hsm, '-OutFile', $file, '-StdIn', '-ResultFile', $resultFile) | ForEach-Object { '"' + $_ + '"' }
    [IO.File]::WriteAllText($launcher, "Start-Process -FilePath `"$powerShell`" -ArgumentList '$($arguments -join ' ')' -RedirectStandardInput '$inputFile' -RedirectStandardOutput '$answerFile'`r`n")
    $null = Invoke-Process $powerShell "-NoProfile -ExecutionPolicy Bypass -File `"$launcher`"" $null @{}
    $saved = $false
    $deadline = (Get-Date).AddSeconds(60)
    while ((Get-Date) -lt $deadline -and -not $saved) {
        $saved = Test-IsThere $file
        if (-not $saved) {
            Start-Sleep -Milliseconds 200
        }
    }
    $left = $false
    $deadline = (Get-Date).AddSeconds(30)
    while ((Get-Date) -lt $deadline -and -not $left) {
        $running = Get-CimInstance Win32_Process | Where-Object { $_.CommandLine -like "*-ResultFile*`"$resultFile`"*" }
        $left = $null -eq $running
        if (-not $left) {
            Start-Sleep -Milliseconds 200
        }
    }
    $answer = if (Test-IsThere $answerFile) { [IO.File]::ReadAllText($answerFile) -replace "`r?`n", ' | ' } else { '(no answer)' }
    Confirm-That 'the helper of a window whose opener is gone: the token is saved, and the helper removes the result file itself' ($left -and [IO.File]::ReadAllText($file) -eq "Authorization: Bearer $goodToken`n" -and -not (Test-IsThere $resultFile)) "the helper still runs: $(-not $left); its answer: $answer; the result file is there: $(Test-IsThere $resultFile)"
    Remove-Item -LiteralPath $resultFile, $file -Force -ErrorAction SilentlyContinue

    # -Pause is for a window, where somebody presses Enter. With the input redirected, left open
    # and empty as the shell of an agent leaves it, the helper must not wait for it.
    Remove-Item -LiteralPath $file -Force -ErrorAction SilentlyContinue
    $run = Invoke-Helper @('-Kind', 'token', '-Server', "$hsm/nothing", '-OutFile', $file, '-StdIn', '-Pause') $goodToken -KeepInputOpen
    Confirm-That '-Pause with the input redirected, a failure: the helper leaves by itself with its exit code' ($run.Code -eq 4 -and $run.Out -like '*Could not check the token*') "exit $($run.Code): $($run.Out) $($run.Err)"
    $run = Invoke-Helper @('-Kind', 'token', '-Server', $hsm, '-OutFile', $file, '-StdIn', '-Pause') $goodToken -KeepInputOpen
    Confirm-That '-Pause with the input redirected, saved: the helper leaves by itself' ($run.Code -eq 0) "exit $($run.Code): $($run.Out) $($run.Err)"
    Remove-Item -LiteralPath $file -Force -ErrorAction SilentlyContinue

    $run = Invoke-Helper @('-Help') $null
    Confirm-That '-Help: exit 0' ($run.Code -eq 0 -and $run.Out -like '*asks for a secret*') "exit $($run.Code): $($run.Out)"
} finally {
    if ($null -ne $server) {
        Stop-Job $server -ErrorAction SilentlyContinue
        Remove-Job $server -Force -ErrorAction SilentlyContinue
    }
    foreach ($link in $links) {
        Remove-Link $link
    }
    if (Test-IsThere $root) {
        Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
    }
}

Write-Host ""
if ($failures.Count -eq 0) {
    Write-Host "PASSED: $checks checks" -ForegroundColor Green
    exit 0
}
Write-Host "FAILED: $($failures.Count) of $checks checks" -ForegroundColor Red
exit 1
