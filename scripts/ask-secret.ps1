<#
.SYNOPSIS
Asks for a secret HSM needs, checks it, and stores it where an agent can use it without seeing it.

.DESCRIPTION
An agent that sets up HSM (AGENT-SETUP.md) must never see a secret: the person types it into this
helper. The helper reads the value hidden, checks it before anything is saved, and writes it to a
file only the user can read, outside any repository. It prints the kind, the length and the result
of the check, never the value: the value is in no command line, no message, and no file but the one
it is saved to.

Kinds:
  token      An HSM personal token. Checked with GET <server>/api/v1/products, which answers 200
             for a token the server knows. Saved as one line, `Authorization: Bearer <token>`: the
             header file of `curl -H @<file>`.
  bot-token  A Telegram bot token. Checked with Telegram getMe, which answers the bot's username.
             Saved as JSON, botName and botToken: the body of PATCH /api/v1/telegram-bot.

Files, unless -OutFile says otherwise: %USERPROFILE%\.hsm\hsm-auth.header and telegram-bot.json,
with access for the user's account, SYSTEM and Administrators alone. A path inside a repository is
refused, where a link of its way leads included, and so is a file that exists, unless -Force is
given, and a path that ends in a backslash: it names a folder. What is at the path, and where
its folder leads, is looked at again right before the file is saved: a second run that was open
at the same time may have saved one first, and a link of the way may have been turned elsewhere.

The value is typed into a terminal, hidden. The shell an agent runs commands in takes no typing:
there the helper opens a window of its own for the user or, with -NoWindow or where no window can
be shown (a service, an SSH session), prints the command for the user to run in a terminal. The
window waits for Enter before it closes, a failure too, and what it said last is printed by the
helper that opened it: the reason of a failure reaches the agent as well as the user.

The address getMe is asked at, HSM_ASK_SECRET_TELEGRAM_API, is for the helper's own tests: an
address of this machine alone, which the prompt names.

A request to an address of this machine goes there directly, whatever proxy the environment names:
over plain http that proxy would carry the token off the machine.

The wait for the window has no time limit. Run the helper with a long timeout or in the
background, and should that run be cut off before the helper answers, wait for the file instead of
starting another: the window goes on.

Exit codes: 0 saved; 1 wrong use; 2 nothing, or nothing that looks like the kind, was entered;
3 the server, or Telegram, rejected it; 4 it could not be checked; 5 it could not be saved;
6 there was no terminal to type into, and no window was opened.

.PARAMETER Kind
token or bot-token.

.PARAMETER Server
The address of the HSM server, https://<HSM_DOMAIN>. Kind token needs it. Plain http is taken from
localhost, 127.0.0.1 and ::1 alone.

.PARAMETER OutFile
Where to save. Default: the file of the kind under %USERPROFILE%\.hsm.

.PARAMETER Force
Replace the file when it exists.

.PARAMETER SkipCertificateCheck
Kind token: do not check the certificate of the server, for a self-signed one. Whoever stands
between this machine and the server can then read the token. Kind bot-token takes no
-SkipCertificateCheck: the certificate of Telegram is checked always.

.PARAMETER StdIn
Read the value from standard input instead of a terminal: for a password manager that pipes it,
and for the helper's own tests. Nothing is echoed.

.PARAMETER DryRun
Print what would be asked, checked and saved, where the value would be typed, and whether it can be
saved. Nothing is asked, sent or saved.

.PARAMETER NoWindow
Never open a window. With no terminal to type into, print the command to run instead.

.PARAMETER Pause
Wait for Enter before leaving, however the run ends, a failure too: for a window that closes when
the script ends, with what it said. The helper passes it on itself when it opens a window.

.PARAMETER ResultFile
A file that takes what the helper says, one line each. The helper that opened a window reads its
last line when the window closed: the reason of a failure, which the window would take with it.
Never the value. The helper passes it on itself when it opens a window, and the helper in the
window removes the file itself when the one that opened it is gone by then.

.PARAMETER Help
Print this help.

.EXAMPLE
.\ask-secret.ps1 -Kind token -Server https://hsm.example.com

.EXAMPLE
.\ask-secret.ps1 -Kind bot-token

.EXAMPLE
.\ask-secret.ps1 -Kind token -Server https://hsm.example.com -DryRun
#>
# After the help: before it, Get-Help finds no help in the script.
#Requires -Version 5.1
[CmdletBinding()]
param(
    [ValidateSet('token', 'bot-token')]
    [string] $Kind,

    [string] $Server,

    [string] $OutFile,

    [switch] $Force,

    [switch] $SkipCertificateCheck,

    [switch] $StdIn,

    [switch] $DryRun,

    [switch] $NoWindow,

    [switch] $Pause,

    [string] $ResultFile,

    [switch] $Help
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'

# Before PSModulePath is set below: -Help asks nothing of the modules, and leaves the session it
# runs in untouched.
if ($Help) {
    Get-Help -Full $PSCommandPath | Out-Host
    exit 0
}

# PSModulePath is set below for the run of the helper alone and given back in the finally block:
# run in the session of a user (.\ask-secret.ps1), the helper leaves the session as it found it.
$modulePathBefore = $env:PSModulePath
if ($PSVersionTable.PSVersion.Major -lt 6) {
    # Started through a shell that began in PowerShell 7, PSModulePath names the modules of
    # PowerShell 7: Windows PowerShell would load those, and Get-Acl and Set-Acl would fail on
    # the file that is saved. What Windows PowerShell starts with by itself is set here, before
    # any cmdlet of a module is called, for the run of the helper alone: a session keeps its own,
    # the modules of its current user and the ones it added itself.
    $modulePath = [Environment]::GetEnvironmentVariable('PSModulePath', 'Machine')
    if (-not $modulePath) {
        $modulePath = "$env:ProgramFiles\WindowsPowerShell\Modules;$env:SystemRoot\system32\WindowsPowerShell\v1.0\Modules"
    }
    $env:PSModulePath = (@($modulePath, [Environment]::GetEnvironmentVariable('PSModulePath', 'User')) | Where-Object { $_ }) -join ';'
}

if ([Environment]::OSVersion.Platform -ne 'Win32NT') {
    'ask-secret.ps1 is for Windows. On macOS and Linux run ask-secret.sh.' | Out-Host
    exit 1
}

# The exit codes of .DESCRIPTION, the same in ask-secret.sh.
$usage = 1
$notAToken = 2
$rejected = 3
$notChecked = 4
$notSaved = 5
$noTerminal = 6

$attemptLimit = 3
$timeoutSeconds = 30
$valueLimit = 512
$telegramApi = 'https://api.telegram.org'

$kindNames = @{ token = 'personal token'; 'bot-token' = 'bot token' }
$defaultFiles = @{ token = 'hsm-auth.header'; 'bot-token' = 'telegram-bot.json' }
$hints = @{
    token      = 'Where to get it: the HSM web UI, the menu under your user name, Personal tokens. The token is shown once.'
    'bot-token' = 'Where to get it: in Telegram, the chat with @BotFather: /mybots, the bot, API Token (/newbot makes a bot).'
}

# Everything the helper says is written here, failures too: an agent reads one stream. Captured,
# it is UTF-8 whatever the console's code page is, a path can hold any character. On a terminal
# it is the console's own writer, which flushes by itself and has no AutoFlush to set.
if ([Console]::IsOutputRedirected) {
    $script:sayWriter = [IO.StreamWriter]::new([Console]::OpenStandardOutput(), [Text.UTF8Encoding]::new($false))
    $script:sayWriter.AutoFlush = $true
} else {
    $script:sayWriter = [Console]::Out
}

# -ResultFile as a full path: what is said is written there too (Add-SaidLine). Nothing without
# the parameter.
$resultPath = $null

# The process that started this helper, known when it writes a result file: the helper that
# opened the window. Gone once the window closed (the run of the agent that started it was cut
# off), nobody reads the file: this helper removes it then.
$startedBy = $null

function Say([string] $Text) {
    $script:sayWriter.WriteLine($Text)
    Add-SaidLine $Text
}

function Add-SaidLine([string] $Text) {
    # -ResultFile: what is said is written there too, line by line. When that fails, nothing
    # changes here: the helper that opened the window then knows the exit code alone.
    if (-not $resultPath) {
        return
    }
    try {
        [IO.File]::AppendAllText($resultPath, $Text + "`n", [Text.UTF8Encoding]::new($false))
    } catch {
        # Not handed back then.
    }
}

function Stop-Script([int] $Code, [string] $Text) {
    Say $Text
    exit $Code
}

# Windows PowerShell on an old .NET speaks TLS 1.0 alone unless told otherwise. What is changed
# in this process is given back at the end: run in the session of a user, the helper leaves the
# session as it was.
$protocolsBefore = [Net.ServicePointManager]::SecurityProtocol
$certificateCallbackBefore = [Net.ServicePointManager]::ServerCertificateValidationCallback
if ($PSVersionTable.PSVersion.Major -lt 6) {
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
}
Add-Type -AssemblyName System.Net.Http

# -SkipCertificateCheck: the method that takes every certificate, made before anything is asked for.
$script:certificateBypass = $null
$script:acceptOfMessage = [System.Func[System.Net.Http.HttpRequestMessage, System.Security.Cryptography.X509Certificates.X509Certificate2, System.Security.Cryptography.X509Certificates.X509Chain, System.Net.Security.SslPolicyErrors, bool]]


function Test-IsOfThisMachine([Uri] $Address) {
    # Whether an address is of this machine: localhost, 127.0.0.1 or the loopback of IPv6. ::1 is
    # known by what it is: .NET Framework writes the address out in full, [0000:0000:...:0001].
    return ('localhost', '127.0.0.1' -contains $Address.Host) -or ($Address.HostNameType -eq 'IPv6' -and $Address.IsLoopback)
}

function Get-AddressRoot([string] $Address, [string] $Option) {
    # An absolute http or https address without user information, query or fragment, cut after
    # its path: scheme://host[:port][/path]. Plain http is taken from this machine alone: to any
    # other address the token would travel in clear.
    $parsed = $null
    if (-not [Uri]::TryCreate($Address, [UriKind]::Absolute, [ref] $parsed) -or $parsed.UserInfo) {
        Stop-Script $usage "$Option must be an address like https://<HSM_DOMAIN>, without a password or a query."
    }
    if ($parsed.Scheme -ne 'https' -and -not ($parsed.Scheme -eq 'http' -and (Test-IsOfThisMachine $parsed))) {
        # The address is not repeated: what was given there is not ours to print.
        Stop-Script $usage "$Option must be https://. Plain http:// is taken from localhost, 127.0.0.1 and ::1 alone."
    }
    if ($parsed.Query -or $parsed.Fragment) {
        Stop-Script $usage "$Option must have no query and no fragment."
    }
    $root = $parsed.GetLeftPart([UriPartial]::Path).TrimEnd('/')
    if ($parsed.HostNameType -eq 'IPv6') {
        # The address as it is written, [::1]: Windows PowerShell writes it out in full.
        $root = $root.Replace($parsed.Host, '[' + [Net.IPAddress]::Parse($parsed.Host.Trim('[', ']')) + ']')
    }
    if ($root -cnotmatch '^[A-Za-z0-9._~:/\[\]-]+$') {
        # Nothing in it that a shell would read: the address is in the command printed for a terminal.
        Stop-Script $usage "$Option must be an address like https://<HSM_DOMAIN>, of letters, digits and -._~:/[] alone."
    }
    return $root
}

function Get-Authority([string] $Root) {
    # The host and the port of an address that came out of Get-AddressRoot, as it is written there.
    return $Root.Substring($Root.IndexOf('://') + 3) -replace '/.*$', ''
}

function Test-IsThere([string] $Path) {
    # Test-Path answers false for a link whose target is gone, and for nothing here.
    return $null -ne (Get-Item -LiteralPath $Path -Force -ErrorAction SilentlyContinue)
}

function Get-Parts([string] $Path) {
    # The folders of a full path, its root left out.
    return @($Path.Substring([IO.Path]::GetPathRoot($Path).Length) -split '[\\/]' | Where-Object { $_ })
}

function Get-FinalPath([string] $Path) {
    # The path as the file system knows it: every link of its way followed, a junction or a
    # symbolic link to a folder, as the file system follows them when a file is saved there. A
    # link can take the file into another folder, where a repository can be (a folder of dot
    # files kept by stow, for one), and a link whose target is not there yet leads there all the
    # same. The folder need not be there: what is not there yet can be no link, and is appended
    # as it is written. Nothing can be done where the way cannot be followed: something that is
    # no folder is in it, or more than 64 links are. The message is that of ask-secret.sh.
    $unreachable = "$target cannot be saved: the folder $Path cannot be reached (something that is no folder is in its way, or it leads through more than 64 links)."
    $full = [IO.Path]::GetFullPath($Path)
    $final = [IO.Path]::GetPathRoot($full)
    $pending = New-Object Collections.Queue
    foreach ($part in @(Get-Parts $full)) {
        $pending.Enqueue($part)
    }
    $followed = 0
    while ($pending.Count -gt 0) {
        $next = Join-Path $final $pending.Dequeue()
        $item = Get-Item -LiteralPath $next -Force -ErrorAction SilentlyContinue
        if ($item -and -not $item.PSIsContainer) {
            # Something that is no folder is in the way, and cannot be made one.
            Stop-Script $notSaved $unreachable
        }
        $linkType = if ($item) { $item.LinkType } else { $null }
        $linkTarget = if ($item) { [string](@($item.Target)[0]) } else { '' }
        # Older systems write \??\ before the target of a junction. A mount point of a volume
        # names the volume, and no path: it is gone through as the folder it stands for.
        if ($linkTarget.StartsWith('\??\')) {
            $linkTarget = $linkTarget.Substring(4)
        }
        if ($linkType -and $linkTarget -and $linkTarget -notmatch 'Volume\{') {
            # The way of the link's own folder is walked the same: it can lead through links too.
            # A way that never ends (a link that leads to itself) is cut off, for it leads nowhere.
            $followed++
            if ($followed -gt 64) {
                Stop-Script $notSaved $unreachable
            }
            if (-not [IO.Path]::IsPathRooted($linkTarget)) {
                # A symbolic link can name its target as the way from its own folder.
                $linkTarget = Join-Path $final $linkTarget
            }
            $linkTarget = [IO.Path]::GetFullPath($linkTarget)
            $rest = $pending
            $pending = New-Object Collections.Queue
            foreach ($part in @(Get-Parts $linkTarget)) {
                $pending.Enqueue($part)
            }
            foreach ($part in $rest) {
                $pending.Enqueue($part)
            }
            $final = [IO.Path]::GetPathRoot($linkTarget)
        } else {
            $final = $next
        }
    }
    return $final
}

function Get-FileProblem([string] $Path) {
    # Why the file that is at the path stops the run, or nothing: without -Force any file, a
    # link to a folder included; with it a folder alone, a link to one included. Asked before
    # anything is typed, and again right before the file is saved.
    if (-not (Test-IsThere $Path)) {
        return $null
    }
    if (-not $Force) {
        return "$Path exists already. To replace it, add -Force."
    }
    if (Test-Path -LiteralPath $Path -PathType Container) {
        return "$Path is a folder."
    }
    return $null
}

function Find-Repository([string] $Directory) {
    # The root of the repository the directory lies in, or nothing. A work tree and a submodule
    # keep a .git file, a clone a .git folder.
    $directory = Get-FinalPath $Directory
    while ($directory) {
        foreach ($name in '.git', '.hg', '.svn') {
            if (Test-IsThere (Join-Path $directory $name)) {
                return $directory
            }
        }
        $parent = [IO.Path]::GetDirectoryName($directory)
        if ($parent -eq $directory) {
            break
        }
        $directory = $parent
    }
    return $null
}

function Get-RepositoryProblem([string] $Folder) {
    # What is to say when the folder lies in a repository, or nothing. Looked at before anything
    # is typed, and again right before the file is saved: a link of the way can have been turned
    # elsewhere while the value was typed. A way that cannot be followed ends the run in
    # Get-FinalPath.
    $repository = Find-Repository $Folder
    if ($null -ne $repository) {
        return "$target is inside a repository ($repository), where a file can be committed. Pass -OutFile with a path outside it."
    }
    return $null
}

function Get-PrivateAcl([bool] $Folder) {
    $acl = if ($Folder) { New-Object Security.AccessControl.DirectorySecurity } else { New-Object Security.AccessControl.FileSecurity }
    $acl.SetAccessRuleProtection($true, $false)
    $acl.SetOwner($script:account)
    foreach ($sid in $script:trustedSids) {
        $inherit = if ($Folder) { [Security.AccessControl.InheritanceFlags] 'ContainerInherit, ObjectInherit' } else { [Security.AccessControl.InheritanceFlags]::None }
        $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($sid, 'FullControl', $inherit, [Security.AccessControl.PropagationFlags]::None, 'Allow')))
    }
    return $acl
}

function Assert-IsPrivate([string] $Path, [bool] $Folder) {
    # True when nothing but the trusted accounts has any access, inherited or not.
    $acl = Get-Acl -LiteralPath $Path
    if (-not $acl.AreAccessRulesProtected) {
        return $false
    }
    $trusted = @($script:trustedSids | ForEach-Object { $_.Value })
    foreach ($rule in $acl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier])) {
        if ($rule.AccessControlType -ne 'Allow' -or $trusted -notcontains $rule.IdentityReference.Value) {
            return $false
        }
    }
    return $true
}

function New-PrivateFolder([string] $Path) {
    try {
        # Without -Force: a folder made by someone else meanwhile is not ours to change.
        New-Item -ItemType Directory -Path $Path | Out-Null
        Set-Acl -LiteralPath $Path -AclObject (Get-PrivateAcl $true)
    } catch {
        Stop-Script $notSaved "The folder $Path cannot be made: $($_.Exception.GetBaseException().Message)"
    }
}

function New-PrivateFile([string] $Path) {
    # An empty file, the user's accounts alone from its first moment: what is written into it
    # comes after. Without -Force: a file made by someone else meanwhile is not ours to change.
    New-Item -ItemType File -Path $Path | Out-Null
    try {
        Set-Acl -LiteralPath $Path -AclObject (Get-PrivateAcl $false)
        if (-not (Assert-IsPrivate $Path $false)) {
            throw 'The file could not be made private.'
        }
    } catch {
        # Not private, then not kept: what was made for it does not stay behind.
        Remove-Item -LiteralPath $Path -Force -ErrorAction SilentlyContinue
        throw
    }
}

function Save-PrivateFile([string] $Path, [string] $Content) {
    # The file is made private while still empty, and takes its content only then. It is moved
    # into place at the end: a link of the same name is replaced, never written through. What is
    # there is moved aside first, and back when the new file cannot go in its place: it is not
    # deleted before the new one is there. Not [IO.File]::Replace: it gives the new file the
    # access rules of the old one, and without a file to keep that one in, one of its failures
    # leaves neither in place.
    #
    # What is at the path is looked at again right before anything is made: the look before the
    # value was typed is minutes ago, and a second window, open at the same time, may have saved
    # first. Without -Force the move of the file system alone makes the name, and answers when
    # it is taken by then: what came in between is somebody's, as what was there before. The
    # folder is looked at where it leads again as well: a link of its way can have been turned
    # elsewhere.
    $folder = Split-Path -Parent $Path
    $aside = Join-Path $folder ('.' + (Split-Path -Leaf $Path) + '.' + [guid]::NewGuid().ToString('N') + '.old')
    $temporary = Join-Path $folder ('.' + (Split-Path -Leaf $Path) + '.' + [guid]::NewGuid().ToString('N') + '.tmp')
    $inPlace = $false
    try {
        $problem = Get-FileProblem $Path
        if ($null -ne $problem) {
            Stop-Script $notSaved $problem
        }
        $problem = Get-RepositoryProblem $folder
        if ($null -ne $problem) {
            Stop-Script $notSaved $problem
        }
        New-PrivateFile $temporary
        [IO.File]::WriteAllText($temporary, $Content, [Text.UTF8Encoding]::new($false))
        if ($Force -and (Test-IsThere $Path)) {
            [IO.File]::Move($Path, $aside)
            try {
                [IO.File]::Move($temporary, $Path)
            } catch {
                [IO.File]::Move($aside, $Path)
                throw
            }
        } else {
            [IO.File]::Move($temporary, $Path)
        }
        $inPlace = $true
        if (-not (Assert-IsPrivate $Path $false)) {
            Remove-Item -LiteralPath $Path -Force
            throw 'The file did not stay private.'
        }
    } catch {
        $problem = Get-FileProblem $Path
        if ($null -ne $problem) {
            Stop-Script $notSaved $problem
        }
        Stop-Script $notSaved "$Path cannot be saved: $($_.Exception.GetBaseException().Message)"
    } finally {
        if (Test-IsThere $temporary) {
            Remove-Item -LiteralPath $temporary -Force -ErrorAction SilentlyContinue
        }
        if ($inPlace -and (Test-IsThere $aside)) {
            if (Test-IsThere $Path) {
                # The new file is there and stays: what was there is replaced, and the copy of it
                # set aside is kept for nobody, for it holds the token that was there before.
                Remove-Item -LiteralPath $aside -Force -ErrorAction SilentlyContinue
            } else {
                # The new file did not stay, and its place is empty: what was there comes back.
                try {
                    [IO.File]::Move($aside, $Path)
                } catch {
                    # It stays aside then, the only copy of what was there.
                }
            }
        }
    }
}

function Add-CertificateBypass {
    # -SkipCertificateCheck. The accepting method is compiled, not written as a script block: it
    # is called on the thread of the TLS handshake, where no runspace is. It is made before
    # anything is asked for: when it cannot be made, that is told with no token typed.
    try {
        if ($PSVersionTable.PSVersion.Major -lt 6) {
            # .NET Framework: its handler asks the ServicePointManager. The compiler of Windows
            # PowerShell knows the assemblies of the system alone, and this method needs no other.
            if (-not ('AskSecret.CertificateBypassOfServer' -as [type])) {
                Add-Type -TypeDefinition @'
using System;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

namespace AskSecret
{
    // -SkipCertificateCheck: every certificate is taken, whatever it says.
    public static class CertificateBypassOfServer
    {
        public static bool Accept(object sender, X509Certificate certificate, X509Chain chain, SslPolicyErrors errors)
        {
            return true;
        }
    }
}
'@
            }
            $accept = [Net.Security.RemoteCertificateValidationCallback]
            [Net.ServicePointManager]::ServerCertificateValidationCallback = [AskSecret.CertificateBypassOfServer].GetMethod('Accept').CreateDelegate($accept, $null)
        } else {
            if (-not ('AskSecret.CertificateBypassOfMessage' -as [type])) {
                Add-Type -TypeDefinition @'
using System;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

namespace AskSecret
{
    // -SkipCertificateCheck: every certificate is taken, whatever it says.
    public static class CertificateBypassOfMessage
    {
        public static bool Accept(HttpRequestMessage message, X509Certificate2 certificate, X509Chain chain, SslPolicyErrors errors)
        {
            return true;
        }
    }
}
'@
            }
            $script:certificateBypass = [AskSecret.CertificateBypassOfMessage].GetMethod('Accept').CreateDelegate($script:acceptOfMessage, $null)
        }
    } catch {
        Stop-Script $usage "The certificate of the server cannot be left unchecked here ($($_.Exception.GetBaseException().GetType().Name)). Run without -SkipCertificateCheck."
    }
}

function Get-FailureKind([Exception] $Failure) {
    # What went wrong on the road, in a word. The exception's own text is not returned: a failure
    # on the road to Telegram carries the request's address, the token included.
    $unresolved = $false
    $unreached = $false
    $timedOut = $false
    for ($exception = $Failure; $null -ne $exception; $exception = $exception.InnerException) {
        if ($exception -is [Security.Authentication.AuthenticationException]) {
            return 'certificate'
        }
        if ($exception -is [IO.IOException]) {
            # The connection was closed while it was made: by a server that closes it, and on some
            # roads of .NET by an untrusted certificate, with nothing here to tell the two apart.
            return 'closed'
        }
        if ($exception -is [TimeoutException] -or $exception -is [Threading.Tasks.TaskCanceledException]) {
            $timedOut = $true
        }
        if ($exception -is [Net.WebException]) {
            switch ($exception.Status) {
                'TrustFailure'              { return 'certificate' }
                'SecureChannelFailure'      { return 'certificate' }
                'NameResolutionFailure'     { $unresolved = $true }
                'ProxyNameResolutionFailure' { $unresolved = $true }
                'Timeout'                   { $timedOut = $true }
                'RequestCanceled'           { $timedOut = $true }
                default                     { $unreached = $true }
            }
        }
        if ($exception -is [Net.Sockets.SocketException]) {
            if ($exception.SocketErrorCode -in 'HostNotFound', 'NoData', 'TryAgain') {
                $unresolved = $true
            } else {
                $unreached = $true
            }
        }
    }
    if ($timedOut) {
        return 'timeout'
    }
    if ($unresolved) {
        return 'resolve'
    }
    if ($unreached) {
        return 'connect'
    }
    return 'unknown'
}

function Get-RoadProblem([string] $Failure, [string] $Authority, [string] $SkipOption) {
    # $SkipOption: what leaves the certificate unchecked, for a server whose certificate the user
    # may decide to take. Nothing for Telegram: its certificate is checked always, and the option
    # is refused for a bot token.
    $advice = if ($SkipOption) { " (with a self-signed one, add $SkipOption)" } else { '' }
    switch ($Failure) {
        'certificate' { return "the certificate of $Authority is not trusted$advice" }
        'closed'      { return "the connection to $Authority was closed while it was made. Most often the certificate of $Authority is not trusted$advice; a server that closes the connection does the same" }
        'resolve'     { return "the name $Authority cannot be resolved. Check the address" }
        'connect'     { return "nothing answers at $Authority. Check the address and the network" }
        'timeout'     { return "$Authority did not answer within $timeoutSeconds seconds" }
        default       { return "the request failed ($Failure)" }
    }
}

function Get-HttpAnswer([string] $Url, [string] $Token, [bool] $ReadBody) {
    # One GET. The token travels in the Authorization header and in no command line, and is not
    # sent after a redirect. Answers the status code and, when asked, the body; when the road
    # itself fails, a status of 0 and what went wrong on it. Where a redirect points to is not
    # answered: it is what the server says, and ask-secret.sh passes none of it on either.
    $handler = $null
    $client = $null
    $request = $null
    $response = $null
    try {
        $handler = New-Object System.Net.Http.HttpClientHandler
        $handler.AllowAutoRedirect = $false
        if (Test-IsOfThisMachine ([Uri] $Url)) {
            # Asked directly: a proxy of the environment would take the token off this machine,
            # over plain http in clear.
            $handler.UseProxy = $false
        }
        if ($SkipCertificateCheck -and $null -ne $script:certificateBypass) {
            $handler.ServerCertificateCustomValidationCallback = $script:certificateBypass
        }
        $client = New-Object System.Net.Http.HttpClient($handler)
        $client.Timeout = [TimeSpan]::FromSeconds($timeoutSeconds)
        $client.MaxResponseContentBufferSize = 1MB
        $request = New-Object System.Net.Http.HttpRequestMessage([Net.Http.HttpMethod]::Get, $Url)
        if ($Token) {
            $request.Headers.Authorization = New-Object System.Net.Http.Headers.AuthenticationHeaderValue('Bearer', $Token)
        }
        $response = $client.SendAsync($request, [Net.Http.HttpCompletionOption]::ResponseHeadersRead).GetAwaiter().GetResult()
        $body = $null
        if ($ReadBody) {
            $body = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
        }
        return [pscustomobject]@{ Status = [int] $response.StatusCode; Body = $body; Failure = $null }
    } catch {
        return [pscustomobject]@{ Status = 0; Body = $null; Failure = (Get-FailureKind $_.Exception) }
    } finally {
        if ($null -ne $response) { $response.Dispose() }
        if ($null -ne $request) { $request.Dispose() }
        if ($null -ne $client) { $client.Dispose() }
        if ($null -ne $handler) { $handler.Dispose() }
    }
}

function Get-ShapeProblem([string] $Value) {
    # Why the value cannot be a token of the kind, or nothing. The value is never in the answer.
    # Of another shape, the person is told the rule itself, and the keyboard layout to check: the
    # value is typed hidden, and with another layout its letters are not Latin, which nobody sees.
    if ([string]::IsNullOrEmpty($Value)) {
        return 'Nothing was entered.'
    }
    if ($Value.Length -gt $valueLimit) {
        return "It has $($Value.Length) characters, more than any token. Copy the token alone."
    }
    if ($Kind -eq 'bot-token') {
        if ($Value -notmatch '^[0-9]+:[A-Za-z0-9_-]+$') {
            return 'A bot token is two parts with a colon between, as @BotFather shows it: 123456789:AA... The first part is digits, the second Latin letters, digits, _ and -. Check the keyboard layout, and copy the token alone, without a space or a line break.'
        }
    } elseif ($Value -notmatch '^[A-Za-z0-9._~+/-]+=*$') {
        return 'It has a character no token has (a token has Latin letters, digits and . _ ~ + / - alone, and = at its end). Check the keyboard layout, and copy the token alone.'
    }
    return $null
}

function New-Verdict([bool] $Accepted, [int] $Code, [string] $Problem, [string] $Username) {
    # What a check answers: accepted or not, and when not, the exit code and what to tell.
    return [pscustomobject]@{ Accepted = $Accepted; Code = $Code; Problem = $Problem; Username = $Username }
}

function Test-PersonalToken([string] $Value) {
    # The check of AGENT-SETUP.md, step 6: GET /api/v1/products answers 200 for a token the server
    # knows.
    Say "Checking the token with GET $checkUrl ..."
    $answer = Get-HttpAnswer $checkUrl $Value $false
    if ($null -ne $answer.Failure) {
        return (New-Verdict $false $notChecked "Could not check the token: $(Get-RoadProblem $answer.Failure $authority '-SkipCertificateCheck')." $null)
    }
    if ($answer.Status -eq 200) {
        Say '  accepted (HTTP 200).'
        return (New-Verdict $true 0 $null $null)
    }
    $code = $notChecked
    $problem = "Could not check the token: the server answered HTTP $($answer.Status)."
    if ($answer.Status -eq 401) {
        $code = $rejected
        $problem = 'The server did not accept the token (HTTP 401): it is no token of this server, or it was revoked.'
    } elseif ($answer.Status -eq 403) {
        $code = $rejected
        $problem = 'The server knows the token but lets it not use the management API (HTTP 403).'
    } elseif ($answer.Status -ge 300 -and $answer.Status -lt 400) {
        $problem = "Could not check the token: $authority sends elsewhere (HTTP $($answer.Status)), and the token is not sent after a redirect. Give the address it points to."
    } elseif ($answer.Status -eq 404) {
        $problem = "Could not check the token: there is no $checkUrl (HTTP 404). Is that the address of the HSM server?"
    }
    return (New-Verdict $false $code $problem $null)
}

function Test-BotToken([string] $Value) {
    # Telegram getMe answers the username of the bot: the botName of the file, and the proof that
    # the token is the bot's.
    if ($telegramOfThisMachine) {
        Say "Checking the token with getMe at $telegramRoot ..."
    } else {
        Say 'Checking the token with Telegram getMe ...'
    }
    $answer = Get-HttpAnswer "$telegramRoot/bot$Value/getMe" $null $true
    # The option that skips the certificate check is not named here: a bot token takes none.
    if ($null -ne $answer.Failure) {
        $problem = "Could not check the token: $(Get-RoadProblem $answer.Failure $telegramAuthority). Where Telegram cannot be reached, set the bot in the web UI (Configuration -> Settings, tab Telegram)."
        return (New-Verdict $false $notChecked $problem $null)
    }
    $ok = $null
    $username = $null
    try {
        $json = $answer.Body | ConvertFrom-Json
        $okProperty = $json.PSObject.Properties['ok']
        if ($null -ne $okProperty) {
            $ok = $okProperty.Value
        }
        $resultProperty = $json.PSObject.Properties['result']
        if ($null -ne $resultProperty) {
            $usernameProperty = $resultProperty.Value.PSObject.Properties['username']
            if ($null -ne $usernameProperty) {
                $username = [string] $usernameProperty.Value
            }
        }
    } catch {
        # No JSON: an answer nobody can use, told of below.
    }
    if ($ok -eq $true -and $username -match '^[A-Za-z0-9_]{5,32}$') {
        Say "  accepted: the bot is @$username."
        return (New-Verdict $true 0 $null $username)
    }
    if ($ok -eq $false) {
        # A refusal of the token comes with 401 (no token of a bot, or revoked) and 404 alone. ok
        # false comes with 429 and a 5xx as well: Telegram did not judge the token then, and a
        # person sent to copy it again is sent for nothing.
        if ($answer.Status -in 401, 404) {
            $problem = "Telegram did not accept the bot token (HTTP $($answer.Status)): it is no token of a bot, or it was revoked."
            return (New-Verdict $false $rejected $problem $null)
        }
        $problem = "Could not check the token: Telegram answered HTTP $($answer.Status) without judging the token."
        if ($answer.Status -eq 429 -or $answer.Status -ge 500) {
            # Telegram asks to wait, or is out of reach for the moment: the same ask again later.
            $problem += ' Try again in a minute.'
        }
        return (New-Verdict $false $notChecked $problem $null)
    }
    $problem = "Could not check the token: Telegram answered HTTP $($answer.Status) without the bot's username."
    return (New-Verdict $false $notChecked $problem $null)
}

function Read-Value {
    # The value, hidden. Piped, it is read and not echoed; on a terminal an asterisk is shown per
    # key and nothing of what is pasted.
    if ($StdIn -and [Console]::IsInputRedirected) {
        return [Console]::In.ReadLine()
    }
    $secure = Read-Host -AsSecureString -Prompt 'Token: '
    $pointer = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure)
    try {
        return [Runtime.InteropServices.Marshal]::PtrToStringBSTR($pointer)
    } finally {
        [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($pointer)
        $secure.Dispose()
    }
}

function Quote-Argument([string] $Argument) {
    # Always in double quotes: cmd and PowerShell read them the same. A ` or a $ inside them
    # PowerShell expands: a path with one is not quoted for it.
    return '"' + $Argument + '"'
}

function Get-OwnArguments {
    # The arguments of another run of this helper: the same ones, without those that say how it was
    # run (they are decided anew). The program itself is not among them: Start-Process takes it
    # apart, and given twice it is taken for a command to run. -OutFile and -Server go as they were
    # taken here, not as they were given. The command is run from a folder of the user's own, and
    # the agent waits for the file where this run resolved it. And what was given as an address can
    # hold what [Uri] drops: a backslash, which under Windows ends the quotes around the argument
    # and takes the ones that follow with it.
    $parts = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', (Quote-Argument $PSCommandPath))
    foreach ($parameter in $boundParameters.Keys) {
        if ($runParameters -contains $parameter) {
            continue
        }
        $parts += '-' + $parameter
        $value = $boundParameters[$parameter]
        if ($value -isnot [Management.Automation.SwitchParameter]) {
            if ($parameter -eq 'OutFile') {
                $value = $target
            } elseif ($parameter -eq 'Server' -and $serverRoot) {
                $value = $serverRoot
            }
            $parts += Quote-Argument ([string] $value)
        }
    }
    return $parts
}

function Print-TheCommand([string] $WhyNoWindow) {
    $why = ''
    if ($WhyNoWindow) {
        $why = " ($WhyNoWindow)"
    }
    Say "There is no terminal here to type into, and no window was opened$why."
    Say 'To type the token, run this in a terminal (PowerShell, cmd or Windows Terminal):'
    Say ('    ' + (Get-OwnCommand) -join ' ')
    exit $noTerminal
}

function Get-OwnCommand {
    # This helper as one command line for a terminal.
    return @(Quote-Argument $powerShellExe) + @(Get-OwnArguments)
}

function Get-WhereTyped {
    # Where the value is typed, as this run goes on to decide it: a dry run says it, and with it
    # the command of the window, to be run as it is.
    if ($StdIn -and [Console]::IsInputRedirected) {
        return 'standard input'
    }
    if ($StdIn -or -not [Console]::IsInputRedirected) {
        return 'the terminal this runs in'
    }
    if (-not $NoWindow -and [Environment]::UserInteractive) {
        return 'a window of this helper''s own, opened with: ' + ((@(Get-OwnCommand) + '-Pause') -join ' ')
    }
    return 'nowhere: there is no terminal, and no window is opened. The command for a terminal is printed (exit code 6)'
}

function Get-LastSaid([string] $Path) {
    # The last line of what the window's helper said, from the result file, which is gone after.
    # Nothing when there is none, or when it cannot be read.
    if (-not $Path -or -not (Test-IsThere $Path)) {
        return $null
    }
    try {
        $lines = @([IO.File]::ReadAllLines($Path, [Text.UTF8Encoding]::new($false)) | Where-Object { $_.Trim() })
        if ($lines.Count -gt 0) {
            return $lines[$lines.Count - 1]
        }
        return $null
    } catch {
        return $null
    } finally {
        Remove-Item -LiteralPath $Path -Force -ErrorAction SilentlyContinue
    }
}

function Start-InOwnWindow {
    # Nobody can type into the shell this runs in: a window of the helper's own is opened for the
    # user, and this waits for it. The window's helper saves the file; its exit code is answered,
    # and what it said last with it: the window is gone by then, and with it the reason of a
    # failure, unless it is written down.
    $windowResult = Join-Path ([IO.Path]::GetTempPath()) ('hsm-ask-secret.' + [guid]::NewGuid().ToString('N') + '.result')
    $process = $null
    try {
        $process = Start-Process -FilePath $powerShellExe -ArgumentList (@(Get-OwnArguments) + @('-ResultFile', (Quote-Argument $windowResult)) + '-Pause') -PassThru
        $null = $process.Handle # read while it runs, for the exit code to be there once it ended
    } catch {
        # Nothing was typed yet: the reason is said as it is.
        Print-TheCommand $_.Exception.GetBaseException().Message
    }
    Say 'There is no terminal here to type into. A window is opened for the token: it waits for it.'
    # Said before the wait, and flushed: the run of the helper may be cut off while the window
    # goes on, and this is what the one that started it reads then.
    Say "If this run is cut off before it answers, do not start another: wait for $target."
    $process.WaitForExit()
    $code = $process.ExitCode
    $said = Get-LastSaid $windowResult
    if ($code -eq 0 -and -not (Test-IsThere $target)) {
        $code = $notSaved
    }
    if ($code -notin 0, $notAToken, $rejected, $notChecked, $notSaved) {
        # Closed before it ended, or ended in a way of its own: a code of the table is answered, for
        # a closed window is nothing entered.
        Say 'The window was closed before the token was saved.'
        $code = $notAToken
    } else {
        switch ($code) {
            0       { Say "Saved $target." }
            2       { Say 'The helper in the window saved nothing: nothing that looks like the token was entered.' }
            3       { Say 'The helper in the window saved nothing: the token was rejected.' }
            4       { Say 'The helper in the window saved nothing: the token could not be checked.' }
            5       { Say 'The helper in the window saved nothing: the file could not be saved.' }
        }
        if ($code -ne 0 -and $said) {
            Say "The window said: $said"
        }
    }
    exit $code
}


try {
    if ($Kind -notin 'token', 'bot-token') {
        Stop-Script $usage 'Pass -Kind token or -Kind bot-token. -Help says more.'
    }
    if ($Kind -eq 'token' -and [string]::IsNullOrWhiteSpace($Server)) {
        Stop-Script $usage 'Kind token needs -Server, the address of the HSM server: https://<HSM_DOMAIN>.'
    }
    if ($Kind -eq 'bot-token' -and $Server) {
        Stop-Script $usage 'Kind bot-token takes no -Server: the token is checked with Telegram.'
    }
    if ($Kind -eq 'bot-token' -and $SkipCertificateCheck) {
        # The bypass is not tied to one address: taken along from step 6 of AGENT-SETUP.md to the
        # bot token of step 10, it would hand the token to whoever stands between this machine and
        # Telegram.
        Stop-Script $usage 'Kind bot-token takes no -SkipCertificateCheck: the certificate of Telegram is checked always.'
    }

    # The parameters as they were bound, kept before a function's own $PSBoundParameters hides them.
    $boundParameters = $PSBoundParameters
    $runParameters = 'StdIn', 'DryRun', 'NoWindow', 'Pause', 'ResultFile', 'Help'
    $powerShellExe = (Get-Process -Id $PID).Path

    # What is private on this machine: the account itself, and the two accounts that can always
    # take a file anyway.
    $script:account = [Security.Principal.WindowsIdentity]::GetCurrent().User
    $script:trustedSids = @($script:account) + @('S-1-5-18', 'S-1-5-32-544' | ForEach-Object { New-Object Security.Principal.SecurityIdentifier($_) })

    $telegramRoot = $telegramApi
    $telegramAuthority = Get-Authority $telegramApi
    $telegramOfThisMachine = $false
    if ($env:HSM_ASK_SECRET_TELEGRAM_API) {
        # For the helper's own tests: an address of this machine alone. The environment is the
        # agent's to set, and the bot token is the person's to give to Telegram: anywhere else it
        # is refused, and of this machine the prompt says that it is not Telegram.
        $telegramRoot = Get-AddressRoot $env:HSM_ASK_SECRET_TELEGRAM_API 'HSM_ASK_SECRET_TELEGRAM_API'
        if (-not (Test-IsOfThisMachine ([Uri] $telegramRoot))) {
            Stop-Script $usage 'HSM_ASK_SECRET_TELEGRAM_API must be an address of this machine (localhost, 127.0.0.1 or ::1): the bot token is checked with Telegram.'
        }
        $telegramAuthority = Get-Authority $telegramRoot
        $telegramOfThisMachine = $true
    }

    $checkUrl = $null
    $authority = $null
    # Set for kind token alone: -Server given empty is bound for a bot token too, and goes into
    # another command as it was given, empty.
    $serverRoot = $null
    if ($Kind -eq 'token') {
        $serverRoot = Get-AddressRoot $Server '-Server'
        $checkUrl = "$serverRoot/api/v1/products"
        $authority = Get-Authority $serverRoot
    }

    $target = if ($OutFile) {
        $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutFile)
    } else {
        Join-Path (Join-Path $HOME '.hsm') $defaultFiles[$Kind]
    }
    if ($target.EndsWith('\')) {
        # A path that ends in a backslash names a folder. In the command of the window, that
        # backslash would end the quotes of the argument and take the ones after it.
        Stop-Script $notSaved "$target names a folder, not a file: -OutFile takes the path of a file, without a backslash at the end."
    }
    $targetFolder = Split-Path -Parent $target

    # What the helper says is written to the result file too, and its last line is printed by the
    # helper that opened a window: never a file that can hold the value. Nothing is written before
    # the file is made, below: a dry run saves nothing.
    $resultWanted = $null
    if ($ResultFile) {
        $resultWanted = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ResultFile)
        if ($resultWanted -eq $target) {
            Stop-Script $usage '-ResultFile must be another file than the one the token is saved to.'
        }
        try {
            # What Windows wrote down when this process was made, and does not change since.
            $startedBy = [int] (Get-CimInstance Win32_Process -Filter "ProcessId=$PID" -ErrorAction Stop).ParentProcessId
        } catch {
            # Not known then: the file stays.
        }
    }

    # Whether the file can be saved is known before anything is asked for: nobody types a token
    # that cannot be kept.
    $problem = Get-RepositoryProblem $targetFolder
    if ($null -ne $problem) {
        Stop-Script $notSaved $problem
    }
    $problem = Get-FileProblem $target
    if ($null -ne $problem) {
        Stop-Script $notSaved $problem
    }

    if ($DryRun) {
        Say 'Dry run: nothing is asked, sent or saved.'
        Say "Kind:        $($kindNames[$Kind])"
        if ($Kind -eq 'token') {
            Say "Check with:  GET $checkUrl, the token in the Authorization header"
        } else {
            Say "Check with:  GET $telegramRoot/bot<token>/getMe"
        }
        $folderNote = if (Test-IsThere $targetFolder) { '' } else { ' (its folder would be made)' }
        Say "Save to:     $target, access: your user account, SYSTEM and Administrators$folderNote"
        Say "Typed into:  $(Get-WhereTyped)"
        if ($SkipCertificateCheck) {
            Say 'The certificate of the server would not be checked.'
        }
        exit 0
    }

    if ($SkipCertificateCheck) {
        # Before anything is asked for: when the certificate cannot be left unchecked here, that
        # is told with no token typed.
        Add-CertificateBypass
    }

    if (-not $StdIn -and [Console]::IsInputRedirected) {
        # Read-Host -AsSecureString waits forever for a console: with none, the value is typed
        # somewhere else.
        if (-not $NoWindow -and [Environment]::UserInteractive) {
            Start-InOwnWindow
        }
        Print-TheCommand
    }

    # After the way out without a terminal: a run that only prints the command makes nothing.
    if (-not (Test-IsThere $targetFolder)) {
        New-PrivateFolder $targetFolder
    }

    if ($resultWanted) {
        # After the dry run and the way out without a terminal, where nothing is said of the run.
        # When the file cannot be made, nothing is handed back: the run goes on as one without
        # -ResultFile, and a file that is there already is not ours to write into.
        try {
            New-PrivateFile $resultWanted
            $resultPath = $resultWanted
        } catch {
            # Not handed back then.
        }
    }

    if ($Pause) {
        $Host.UI.RawUI.WindowTitle = "HSM: $($kindNames[$Kind])"
    }

    $accessNote = 'access: your user account, SYSTEM and Administrators'
    Say ''
    Say $(if ($Kind -eq 'token') { 'HSM personal token' } else { 'Telegram bot token' })
    Say $hints[$Kind]
    Say 'Paste the token and press Enter. An asterisk is shown for each character, nothing of the token itself.'
    if ($Kind -eq 'token') {
        Say "It is checked with GET $checkUrl, then saved to $target, $accessNote."
    } elseif ($telegramOfThisMachine) {
        Say "It is checked with getMe at $telegramRoot, and not with Telegram, then saved to $target, $accessNote."
    } else {
        Say "It is checked with Telegram getMe, then saved to $target, $accessNote."
    }

    $value = $null
    $username = $null
    $attempts = 0
    $piped = $StdIn -and [Console]::IsInputRedirected
    while ($true) {
        if ($piped) {
            $script:sayWriter.Write('Token: ')
            $script:sayWriter.Flush()
        }
        # Spaces around the token, as a paste brings them, are cut away; spaces alone are nothing
        # entered, as in ask-secret.sh, and not a token to ask about again.
        $value = ([string] (Read-Value)).Trim()
        $problem = $null
        $code = $notAToken
        $nothing = [string]::IsNullOrEmpty($value)
        if ($nothing) {
            $problem = 'Nothing was entered.'
        } else {
            $problem = Get-ShapeProblem $value
            if ($null -eq $problem) {
                $verdict = if ($Kind -eq 'token') { Test-PersonalToken $value } else { Test-BotToken $value }
                if ($verdict.Accepted) {
                    $username = $verdict.Username
                    break
                }
                $problem = $verdict.Problem
                $code = $verdict.Code
            }
        }
        $value = $null
        $attempts++
        if ($attempts -ge $attemptLimit -or $piped -or $nothing) {
            Stop-Script $code $problem
        }
        Say $problem
        Say 'Paste it again, or press Enter to stop.'
    }

    $content = if ($Kind -eq 'token') { "Authorization: Bearer $value`n" } else { '{"botName":"' + $username + '","botToken":"' + $value + '"}' + "`n" }
    $length = $value.Length
    $value = $null
    Save-PrivateFile $target $content
    $content = $null

    $what = if ($Kind -eq 'token') { "personal token, $length characters" } else { "bot @$username, token of $length characters" }
    Say "Saved $target`: $what, $accessNote."
} catch {
    # Only the type of the failure: what it says is not ours to print before it is read.
    Stop-Script $notSaved "The helper failed before it saved anything ($($_.Exception.GetBaseException().GetType().Name))."
} finally {
    if ($PSVersionTable.PSVersion.Major -lt 6) {
        [Net.ServicePointManager]::SecurityProtocol = $protocolsBefore
        [Net.ServicePointManager]::ServerCertificateValidationCallback = $certificateCallbackBefore
        # And the PSModulePath the helper replaced: a session it ran in gets its own back.
        $env:PSModulePath = $modulePathBefore
    }
    # -Pause here, where every way out comes through, a failure too: a window closes when the
    # script ends, with what it said. Only where somebody can press Enter: with the input of this
    # process redirected nobody can, and a window it opened waits by itself. A pause that cannot be
    # made does not change the exit code.
    if ($Pause -and -not [Console]::IsInputRedirected) {
        try {
            [void](Read-Host 'Press Enter to close this window')
        } catch {
            # Left without the pause then.
        }
    }
    if ($resultPath -and $startedBy -and -not (Get-Process -Id $startedBy -ErrorAction SilentlyContinue)) {
        # The one that opened the window is gone, and with it the run that would have read the
        # file: it holds nothing for anybody now.
        Remove-Item -LiteralPath $resultPath -Force -ErrorAction SilentlyContinue
    }
}
