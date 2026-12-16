[CmdletBinding()]
param(
    # Git ref whose docs/wiki is published. Default: what is merged.
    [string]$Ref = "origin/master",
    # Folder of the wiki source inside the repository.
    [string]$Source = "docs/wiki",
    # The GitHub wiki repository.
    [string]$WikiUrl = "https://github.com/SoftFx/Hierarchical-Sensor-Monitoring.wiki.git",
    # Existing wiki pages, not yet published from docs/wiki, that may be replaced (e.g. Home.md).
    [string[]]$Overwrite = @(),
    # Also delete pages published earlier from docs/wiki that are no longer in it.
    [switch]$Prune,
    # Commit and push. Without it the script only prints what it would do.
    [switch]$Apply
)

# Publishes docs/wiki/ to the GitHub wiki.
#
# The wiki is also edited by hand, so the script never touches a page it does not own:
# - It owns the pages listed in .docs-wiki-pages in the wiki repository, which it writes on every
#   publish. Those pages are updated freely.
# - A page that exists in the wiki but is not owned (for example Home.md written by hand) is a
#   conflict. It is replaced only when named in -Overwrite; from then on it is owned.
# - GitHub treats page names that differ only in case (Access-keys, Access-Keys) as one page, and shows
#   a page in a subfolder under its file name alone (sub/Concepts.md is Concepts). Such a page counts
#   as the same one and is renamed when it is replaced.
# - A page is deleted only with -Prune, and only when it is owned and no longer in docs/wiki.
#
# Pages are taken from a git ref, not from the working tree, so only committed (by default: merged)
# content is published. Without -Apply nothing is pushed.
#
# Examples:
#   ./scripts/publish-wiki.ps1                                  # dry run from origin/master
#   ./scripts/publish-wiki.ps1 -Ref HEAD                        # dry run of the current branch
#   ./scripts/publish-wiki.ps1 -Overwrite Home.md,_Sidebar.md -Apply

$ErrorActionPreference = "Stop"
$Manifest = ".docs-wiki-pages"

function Invoke-Git {
    # A plain function, so that git options such as -o and -C reach git instead of PowerShell.
    & git @args
    if ($LASTEXITCODE -ne 0) { throw "git $($args -join ' ') failed with exit code $LASTEXITCODE" }
}

function Read-Text([string]$path) {
    # Pages are compared and written with LF line endings, whatever git did on checkout.
    return ([IO.File]::ReadAllText($path)) -replace "`r`n", "`n"
}

function Write-Text([string]$path, [string]$text) {
    [IO.File]::WriteAllText($path, $text, (New-Object Text.UTF8Encoding($false)))
}

$repoRoot = & git rev-parse --show-toplevel
if ($LASTEXITCODE -ne 0 -or -not $repoRoot) { throw "Run this script inside the HSM repository." }
Set-Location $repoRoot.Trim()

$sha = & git rev-parse --verify --quiet --short "$Ref^{commit}"
if ($LASTEXITCODE -ne 0 -or -not $sha) { throw "Unknown ref '$Ref'. For origin/master run 'git fetch origin' first." }
$sha = $sha.Trim()

$work = Join-Path ([IO.Path]::GetTempPath()) ("hsm-wiki-publish-" + [Guid]::NewGuid().ToString("N").Substring(0, 8))
$src = Join-Path $work "src"
$wiki = Join-Path $work "wiki"
New-Item -ItemType Directory -Force -Path $src | Out-Null

try {
    # 1. The source pages at $Ref.
    $tar = Join-Path $work "src.tar"
    Invoke-Git archive --format=tar -o $tar $Ref $Source
    & tar -xf $tar -C $src
    if ($LASTEXITCODE -ne 0) { throw "tar could not extract the source archive." }
    $srcDir = Join-Path $src $Source
    if (-not (Test-Path $srcDir)) { throw "'$Source' does not exist at $Ref." }
    $pages = @(Get-ChildItem -Path $srcDir -File | Where-Object { $_.Name -like "*.md" } | Sort-Object Name)
    $others = @(Get-ChildItem -Path $srcDir -Recurse -File | Where-Object { $_.Name -notlike "*.md" -or $_.DirectoryName -ne $srcDir })
    if ($pages.Count -eq 0) { throw "No pages in '$Source' at $Ref." }
    if ($others.Count -gt 0) {
        throw "Only top-level .md pages are published; '$Source' also has: $(($others | ForEach-Object { $_.FullName.Substring($srcDir.Length + 1) }) -join ', ')"
    }

    # 2. The wiki as it is now.
    Invoke-Git -c core.autocrlf=false clone --quiet $WikiUrl $wiki
    $manifestPath = Join-Path $wiki $Manifest
    $owned = @()
    if (Test-Path $manifestPath) {
        $owned = @((Read-Text $manifestPath) -split "`n" | Where-Object { $_ -and -not $_.StartsWith("#") })
    }

    # 3. The plan.
    $added = @(); $updated = @(); $unchanged = @(); $conflicts = @(); $taken = @()
    $pageNames = @($pages | ForEach-Object { $_.Name })
    $wikiPages = @(Get-ChildItem -Path $wiki -Recurse -File | Where-Object { $_.Name -like "*.md" })
    # Keys of a PowerShell hashtable ignore case: the value is the path the page has in the wiki now.
    $current = @{}
    foreach ($file in $wikiPages) {
        $path = $file.FullName.Substring($wiki.Length + 1) -replace '\\', '/'
        if ($current.ContainsKey($file.Name) -and $pageNames -contains $file.Name) {
            throw "The wiki has two pages named $($file.Name): $($current[$file.Name]) and $path. Remove one of them first."
        }
        $current[$file.Name] = $path
    }
    foreach ($page in $pages) {
        if (-not $current.ContainsKey($page.Name)) { $added += $page.Name; continue }
        $target = Join-Path $wiki $current[$page.Name]
        if ($current[$page.Name] -ceq $page.Name -and (Read-Text $target) -ceq (Read-Text $page.FullName)) { $unchanged += $page.Name; continue }
        if ($owned -contains $page.Name) { $updated += $page.Name; continue }
        if ($Overwrite -contains $page.Name) { $taken += $page.Name; continue }
        $conflicts += $page.Name
    }
    $gone = @($owned | Where-Object { $pageNames -notcontains $_ -and (Test-Path (Join-Path $wiki $_)) })
    $unknownOverwrite = @($Overwrite | Where-Object { $pageNames -notcontains $_ })

    Write-Host "Publishing $Source at $Ref ($sha) to $WikiUrl"
    Write-Host ("  new pages:              " + $(if ($added) { $added -join ', ' } else { '-' }))
    Write-Host ("  updated (owned):        " + $(if ($updated) { $updated -join ', ' } else { '-' }))
    Write-Host ("  replaced (-Overwrite):  " + $(if ($taken) { $taken -join ', ' } else { '-' }))
    Write-Host ("  unchanged:              " + $(if ($unchanged) { $unchanged -join ', ' } else { '-' }))
    if ($gone) {
        $verb = if ($Prune) { "deleted (-Prune):     " } else { "no longer in source:  " }
        Write-Host ("  " + $verb + "  " + ($gone -join ', ') + $(if ($Prune) { '' } else { ' (kept; -Prune deletes them)' }))
    }
    $notOwned = @($wikiPages | Where-Object { $pageNames -notcontains $_.Name -and $owned -notcontains $_.Name })
    Write-Host "  other wiki pages, never touched: $($notOwned.Count)"

    if ($unknownOverwrite) { throw "-Overwrite names pages that are not in '$Source': $($unknownOverwrite -join ', ')" }
    if ($conflicts) {
        Write-Host ""
        Write-Host "Conflicts: these pages exist in the wiki, were not published from $Source, and differ:" -ForegroundColor Yellow
        foreach ($name in $conflicts) {
            $last = (& git -C $wiki log -1 --format="%an, %ad" --date=short -- $current[$name]).Trim()
            $now = if ($current[$name] -cne $name) { ", there as $($current[$name])" } else { '' }
            Write-Host "  $name$now (last changed by $last)" -ForegroundColor Yellow
        }
        Write-Host "Replace them only on purpose: add -Overwrite $($conflicts -join ',')" -ForegroundColor Yellow
        if ($Apply) { throw "Not published: unresolved conflicts." }
    }

    if (-not ($added -or $updated -or $taken -or ($Prune -and $gone))) {
        Write-Host "Nothing to publish."
        return
    }
    if (-not $Apply) {
        Write-Host ""
        Write-Host "Dry run: nothing was pushed. Add -Apply to publish."
        return
    }

    # 4. Publish.
    foreach ($name in @($added + $updated + $taken)) {
        if ($current.ContainsKey($name) -and $current[$name] -cne $name) { Invoke-Git -C $wiki mv -f -- $current[$name] $name }
        Write-Text (Join-Path $wiki $name) (Read-Text (Join-Path $srcDir $name))
    }
    if ($Prune) { foreach ($name in $gone) { Remove-Item (Join-Path $wiki $name) } }
    $newOwned = @($pageNames + @($owned | Where-Object { $pageNames -notcontains $_ -and -not ($Prune -and $gone -contains $_) })) | Sort-Object -Unique
    Write-Text $manifestPath ("# Pages published from $Source by scripts/publish-wiki.ps1; edit them there, not here.`n" + ($newOwned -join "`n") + "`n")

    Invoke-Git -C $wiki add -A
    Invoke-Git -C $wiki commit --quiet -m "Publish $Source from $sha"
    Invoke-Git -C $wiki push --quiet origin HEAD
    Write-Host "Published: $Source at $sha."
}
finally {
    Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue
}
