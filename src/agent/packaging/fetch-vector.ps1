# Fetch the Vector release pinned in src/vector/vector.pin (the Windows build), check it against the
# pinned SHA-256 and lay it out as the agent ships it (product logs, #2040; ADR-0026 point 13). The
# Windows twin of src/probe-linux/packaging/fetch-vector.sh.
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File src/agent/packaging/fetch-vector.ps1 <work-dir>
#
# Downloads https://github.com/vectordotdev/vector/releases/download/v<version>/
# vector-<version>-x86_64-pc-windows-msvc.zip into <work-dir> unless a file with the pinned SHA-256 is
# already there, unpacks it, and assembles <work-dir>\vector-<version>\ - the folder the agent ships as
# <agent dir>\vector\:
#
#   bin\vector.exe          unmodified
#   LICENSE.txt             Vector's licence (MPL-2.0)
#   LICENSE-3rdparty.csv    the third-party components compiled into vector.exe
#   licenses\               their licence texts
#   NOTICE.txt              written here: what this is, that it is unmodified, where its source is
#
# (The Windows archive has no NOTICE file of its own, unlike the Linux one; its config\ examples and
# README are not shipped.) Prints that folder on the last line of stdout. Exits non-zero when the hash
# does not match, the archive lacks the binary or its licence files, or the binary reports another
# version.
param(
    [Parameter(Mandatory = $true, Position = 0)]
    [string] $WorkDir
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue' # Invoke-WebRequest is many times slower with the progress bar

$pin = Join-Path $PSScriptRoot '..\..\vector\vector.pin'

function Get-PinValue([string] $name) {
    $line = Get-Content -LiteralPath $pin | Where-Object { $_ -match "^$name=" } | Select-Object -First 1
    if (-not $line) { throw "no $name in $pin" }
    return ($line -replace "^$name=", '').Trim()
}

$version = Get-PinValue 'VECTOR_VERSION'
$sha256 = Get-PinValue 'VECTOR_WINDOWS_X86_64_ZIP_SHA256'
if ($version -notmatch '^[0-9]+\.[0-9]+\.[0-9]+$' -or $sha256 -notmatch '^[0-9a-f]{64}$') {
    throw "malformed pin in ${pin}: version '$version', sha256 '$sha256'"
}

$archive = "vector-$version-x86_64-pc-windows-msvc.zip"
$url = "https://github.com/vectordotdev/vector/releases/download/v$version/$archive"
New-Item -ItemType Directory -Force -Path $WorkDir | Out-Null
$WorkDir = (Resolve-Path -LiteralPath $WorkDir).Path
$archivePath = Join-Path $WorkDir $archive

function Test-Pin([string] $path) {
    return (Test-Path -LiteralPath $path -PathType Leaf) -and
        ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant() -eq $sha256)
}

if (Test-Pin $archivePath) {
    [Console]::Error.WriteLine("==> $archive already here, SHA-256 matches the pin")
} else {
    [Console]::Error.WriteLine("==> downloading $url")
    $part = "$archivePath.part"
    Remove-Item -LiteralPath $part -Force -ErrorAction SilentlyContinue
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    Invoke-WebRequest -Uri $url -OutFile $part -UseBasicParsing -TimeoutSec 600
    if (-not (Test-Pin $part)) {
        $got = (Get-FileHash -LiteralPath $part -Algorithm SHA256).Hash.ToLowerInvariant()
        Remove-Item -LiteralPath $part -Force
        throw "SHA-256 of the downloaded $archive is $got, the pin says ${sha256}: refusing it"
    }
    Move-Item -LiteralPath $part -Destination $archivePath -Force
}

# Unpack into a scratch folder, then copy only what is shipped.
$unpacked = Join-Path $WorkDir "vector-$version-unpacked"
$out = Join-Path $WorkDir "vector-$version"
Remove-Item -LiteralPath $unpacked, $out -Recurse -Force -ErrorAction SilentlyContinue
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::ExtractToDirectory($archivePath, $unpacked)

foreach ($required in 'bin\vector.exe', 'LICENSE.txt', 'LICENSE-3rdparty.csv', 'licenses') {
    if (-not (Test-Path -LiteralPath (Join-Path $unpacked $required))) {
        $contents = (Get-ChildItem -LiteralPath $unpacked -Name) -join ', '
        throw "the archive has no $required (contents: $contents)"
    }
}

New-Item -ItemType Directory -Force -Path (Join-Path $out 'bin') | Out-Null
Copy-Item -LiteralPath (Join-Path $unpacked 'bin\vector.exe') -Destination (Join-Path $out 'bin\vector.exe')
Copy-Item -LiteralPath (Join-Path $unpacked 'LICENSE.txt'), (Join-Path $unpacked 'LICENSE-3rdparty.csv') -Destination $out
Copy-Item -LiteralPath (Join-Path $unpacked 'licenses') -Destination $out -Recurse
Remove-Item -LiteralPath $unpacked -Recurse -Force

$notice = @"
Vector $version (https://vector.dev), shipped with the HSM Agent to send this computer's product
logs to the log store the HSM server configures.

bin\vector.exe is the x86_64-pc-windows-msvc build of the Vector release v$version, unmodified, as
released by its authors (Copyright 2020 Vector Authors <vector@datadoghq.com>). Vector is licensed
under the Mozilla Public License 2.0: LICENSE.txt in this folder, also https://mozilla.org/MPL/2.0/.
Its source code is the tag of that release:

    https://github.com/vectordotdev/vector/tree/v$version

and the version is what "bin\vector.exe --version" prints.

The licences of the third-party components compiled into vector.exe are listed in
LICENSE-3rdparty.csv and their texts are in licenses\. These files are copied unchanged from the
release archive $archive
(SHA-256 $sha256).

The HSM Agent runs Vector as a separate program (the Windows service HsmVector); the agent's own
licence terms are not affected by Vector's.
"@
# CRLF and ASCII, so Notepad on any Windows shows it as written.
[IO.File]::WriteAllText((Join-Path $out 'NOTICE.txt'), ($notice -replace "`r?`n", "`r`n") + "`r`n", [Text.Encoding]::ASCII)

$reported = (& (Join-Path $out 'bin\vector.exe') --version | Out-String).Trim()
if ($LASTEXITCODE -ne 0 -or -not $reported.StartsWith("vector $version ")) {
    throw "the unpacked binary says '$reported' (exit $LASTEXITCODE), the pin says $version"
}
[Console]::Error.WriteLine("==> $reported")
Write-Output $out
