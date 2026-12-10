<#
.SYNOPSIS
  Packs HSMDataCollector and builds throwaway consumer projects against the package, one per
  target framework, checking which frameworks the package accepts and which it refuses (#2019).

.DESCRIPTION
  The package ships net8.0 and net472 builds. An app on .NET 6 or 7 would get the net472 build
  through NuGet's fallback (warning NU1701), build, and then fail at run time on every send
  (System.Text.Json 8.0.0.5 FileLoadException), so the package refuses it at build time with
  HSMDC0001 (build/net472 and buildTransitive/net472 targets). This script pins that matrix.

  Every consumer restores from the freshly packed package and nuget.org into a packages folder of
  its own under the work folder: the machine's global package cache is neither read nor written,
  so a package of the same version packed earlier can never stand in for this one.

  Needs only the .NET 8 SDK (or later): the net6.0/net7.0 targeting packs and the .NET Framework
  reference assemblies are restored from nuget.org. The net8.0 consumer is also run, which needs
  the .NET 8 runtime.

.PARAMETER WorkDir
  Folder for the packed package, the packages folder and the consumers. Created afresh; removed
  at the end unless -Keep is given. Defaults to a new folder under the system temp folder.

.PARAMETER Keep
  Keep the work folder (for a look at a failing consumer).

.EXAMPLE
  pwsh scripts/test-collector-package-consumers.ps1
#>
[CmdletBinding()]
param(
    [string]$WorkDir,
    [switch]$Keep
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repoRoot = Split-Path -Parent $PSScriptRoot
$collectorProject = Join-Path $repoRoot 'src/collector/HSMDataCollector/HSMDataCollector.csproj'
$packageId = 'HSMDataCollector.HSMDataCollector'

if (-not $WorkDir) {
    $WorkDir = Join-Path ([IO.Path]::GetTempPath()) ("hsm-package-consumers-" + [Guid]::NewGuid().ToString('N').Substring(0, 8))
}
if (Test-Path $WorkDir) { Remove-Item -Recurse -Force $WorkDir }
New-Item -ItemType Directory -Path $WorkDir | Out-Null
$WorkDir = (Resolve-Path $WorkDir).Path

$feed = Join-Path $WorkDir 'feed'
$packages = Join-Path $WorkDir 'packages'

Write-Host "Packing $collectorProject into $feed"
& dotnet pack $collectorProject -c Release -o $feed --nologo -v:q
if ($LASTEXITCODE -ne 0) { throw "dotnet pack failed ($LASTEXITCODE)" }

$nupkg = Get-ChildItem $feed -Filter "$packageId.*.nupkg" | Select-Object -First 1
if (-not $nupkg) { throw "No $packageId package in $feed" }
$version = $nupkg.Name.Substring($packageId.Length + 1) -replace '\.nupkg$', ''
Write-Host "Package version $version"

# Stop the consumers from picking up the repository's MSBuild files when the work folder is
# inside the repository, and give them a package source list of their own.
Set-Content (Join-Path $WorkDir 'Directory.Build.props') '<Project />'
Set-Content (Join-Path $WorkDir 'Directory.Build.targets') '<Project />'
Set-Content (Join-Path $WorkDir 'Directory.Packages.props') '<Project />'
Set-Content (Join-Path $WorkDir 'NuGet.config') @"
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <config>
    <add key="globalPackagesFolder" value="$packages" />
  </config>
  <packageSources>
    <clear />
    <add key="local" value="$feed" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
</configuration>
"@

$program = @'
using System;
using HSMDataCollector.Core;

namespace Consumer
{
    public static class Program
    {
        public static int Main()
        {
            using (var collector = new DataCollector("consumer-check-key"))
            {
                Console.WriteLine("CONSUMER-OK " + collector.GetType().Assembly.GetName().Version);
            }
            return 0;
        }
    }
}
'@

$library = @'
using HSMDataCollector.Core;

namespace Consumer
{
    public static class Uses
    {
        public static string Name => typeof(DataCollector).FullName;
    }
}
'@

function New-Consumer([string]$name, [string]$tfms, [string]$outputType, [string]$source, [string]$extraItems = '') {
    $dir = Join-Path $WorkDir $name
    New-Item -ItemType Directory -Path $dir | Out-Null
    $tfmProperty = if ($tfms.Contains(';')) { "<TargetFrameworks>$tfms</TargetFrameworks>" } else { "<TargetFramework>$tfms</TargetFramework>" }
    Set-Content (Join-Path $dir "$name.csproj") @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    $tfmProperty
    <OutputType>$outputType</OutputType>
    <LangVersion>latest</LangVersion>
    <CheckEolTargetFramework>false</CheckEolTargetFramework>
  </PropertyGroup>
  <ItemGroup>
    $extraItems
  </ItemGroup>
</Project>
"@
    Set-Content (Join-Path $dir 'Code.cs') $source
    return $dir
}

$reference = "<PackageReference Include=`"$packageId`" Version=`"$version`" />"

# Expect: 'ok', or the diagnostic code the build must fail with. Must/MustNot: text the build
# output must / must not contain (used to check that a multi-targeting project is judged per
# target framework).
$cases = @(
    @{ Name = 'net8app';      Tfms = 'net8.0';           Type = 'Exe';     Src = $program; Items = $reference; Expect = 'ok'; Run = $true }
    @{ Name = 'net472app';    Tfms = 'net472';           Type = 'Exe';     Src = $program; Items = $reference; Expect = 'ok' }
    @{ Name = 'net6app';      Tfms = 'net6.0';           Type = 'Exe';     Src = $program; Items = $reference; Expect = 'HSMDC0001'; Must = @('net6.0') }
    @{ Name = 'net7app';      Tfms = 'net7.0';           Type = 'Exe';     Src = $program; Items = $reference; Expect = 'HSMDC0001'; Must = @('net7.0') }
    @{ Name = 'multi8and472'; Tfms = 'net8.0;net472';    Type = 'Exe';     Src = $program; Items = $reference; Expect = 'ok' }
    @{ Name = 'multi8and6';   Tfms = 'net8.0;net6.0';    Type = 'Exe';     Src = $program; Items = $reference; Expect = 'HSMDC0001'; Must = @('targets net6.0'); MustNot = @('targets net8.0') }
    # A .NET Standard library gets the net472 build through the fallback (NU1701) and is not refused:
    # it only compiles against it; the hosting app resolves the package for its own framework.
    @{ Name = 'ns20lib';      Tfms = 'netstandard2.0';   Type = 'Library'; Src = $library; Items = $reference; Expect = 'ok'; AllowFallback = $true }
)

# A .NET 6 app that gets the package only through a .NET Framework library it references:
# the buildTransitive copy of the targets must refuse it too.
$libDir = New-Consumer 'net472lib' 'net472' 'Library' $library $reference
$cases += @{ Name = 'net6viaLib'; Tfms = 'net6.0'; Type = 'Exe'; Src = $program; Items = "<ProjectReference Include=`"$libDir\net472lib.csproj`" />"; Expect = 'HSMDC0001'; Must = @('net6.0') }

$failures = @()
$results = @()
foreach ($case in $cases) {
    $dir = New-Consumer $case.Name $case.Tfms $case.Type $case.Src $case.Items
    $output = & dotnet build $dir --nologo -v:m 2>&1 | Out-String
    $exit = $LASTEXITCODE
    $problems = @()

    if ($case.Expect -eq 'ok') {
        if ($exit -ne 0) { $problems += "build failed ($exit)" }
        if ($output -match 'HSMDC0001') { $problems += 'HSMDC0001 reported' }
        $allowFallback = $case.ContainsKey('AllowFallback') -and $case.AllowFallback
        if (-not $allowFallback -and $output -match 'NU1701') { $problems += 'NU1701 reported (fallback asset used)' }
        if (-not $problems -and $case.ContainsKey('Run') -and $case.Run) {
            $runOutput = & dotnet run --project $dir --no-build 2>&1 | Out-String
            if ($LASTEXITCODE -ne 0 -or $runOutput -notmatch 'CONSUMER-OK') { $problems += "run failed: $runOutput" }
        }
    }
    else {
        if ($exit -eq 0) { $problems += "build succeeded, expected $($case.Expect)" }
        if ($output -notmatch "error $($case.Expect)") { $problems += "no 'error $($case.Expect)' in the output" }
    }
    if ($case.ContainsKey('Must')) { foreach ($text in $case.Must) { if (-not $output.Contains($text)) { $problems += "output lacks '$text'" } } }
    if ($case.ContainsKey('MustNot')) { foreach ($text in $case.MustNot) { if ($output.Contains($text)) { $problems += "output contains '$text'" } } }

    $status = if ($problems) { 'FAIL' } else { 'pass' }
    $results += [pscustomobject]@{ Consumer = $case.Name; Tfms = $case.Tfms; Expected = $case.Expect; Exit = $exit; Result = $status }
    if ($problems) {
        $failures += "$($case.Name): $($problems -join '; ')"
        Write-Host "---- $($case.Name) build output ----"
        Write-Host $output
    }
}

$results | Format-Table -AutoSize | Out-String | Write-Host

if (-not $Keep) { Remove-Item -Recurse -Force $WorkDir -ErrorAction SilentlyContinue }

if ($failures) {
    $failures | ForEach-Object { Write-Host "FAIL $_" }
    exit 1
}
Write-Host 'All package consumers behaved as expected.'

# The last case is a build that has to fail, so $LASTEXITCODE is 1 here, and a pwsh step in GitHub Actions ends
# with it unless the script exits by itself.
exit 0
