[CmdletBinding()]
param(
    [string]$Branch = "master",
    [string]$ImageTag = "main-local",
    [string]$ImageName = "hsmonitoring/hierarchical_sensor_monitoring",
    [string]$DepsImage = "index.docker.io/hsmonitoring/hierarchical_sensor_monitoring_deps:latest",
    [string]$ServerProject = "src/server/HSMServer/HSMServer.csproj",
    [switch]$IncludeAgent,
    [switch]$NoRun,
    [switch]$StayOnBranch
)

# Builds and runs the HSMServer Docker container locally from a given branch,
# reproducing the output of the publish-docker-image step in
# .github/workflows/server-build.yml.
#
# The CI workflow uses the .NET SDK's DefaultContainer publish profile, but on
# Windows Docker Desktop that path fails with CONTAINER1008 ("credentials not
# found in native keychain") because the SDK's HTTP base-image fetch goes
# through docker-credential-desktop, which rejects anonymous DockerHub pulls.
# So instead we do a plain `dotnet publish` to a folder and feed it to
# `docker build` using docker_scripts/HSMserver/Dockerfile.local, which has
# the same base image (hierarchical_sensor_monitoring_deps:latest) and the
# same ENTRYPOINT as the CI-built image.
#
# Then starts the container with docker-compose.yml + a local override that pins the tag.

$ErrorActionPreference = "Stop"

function Test-Tool([string]$name) {
    return [bool](Get-Command $name -ErrorAction SilentlyContinue)
}

function Invoke-Git {
    [CmdletBinding()]
    param(
        [Parameter(ValueFromRemainingArguments = $true)]
        [string[]]$GitArgs
    )
    & git @GitArgs
    if ($LASTEXITCODE -ne 0) {
        throw "git $($GitArgs -join ' ') failed with exit code $LASTEXITCODE"
    }
}

# The release signature of a downloaded artifact (#2117), checked with the repository's verifier and
# key before the artifact is staged, as scripts/stage-linux-probe.sh and server-build.yml check it.
# The .sig stays next to the artifact: the server hands it on.
function Assert-ReleaseSignature([string]$Artifact) {
    $signature = "$Artifact.sig"
    if (-not (Test-Path $signature)) { throw "$([IO.Path]::GetFileName($Artifact)) came without its .sig: a release carries its release signature (#2117)" }
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $repoRoot "keys/verify-release.ps1") -File $Artifact -Signature $signature -PublicKeyPem (Join-Path $repoRoot "keys/hsm-release-1.pub.pem")
    if ($LASTEXITCODE -ne 0) { throw "$([IO.Path]::GetFileName($Artifact)) carries no valid release signature (keys/verify-release.ps1)" }
}

# --- Dependency checks ---
foreach ($tool in @("git", "dotnet", "docker", "node", "npm")) {
    if (-not (Test-Tool $tool)) {
        throw "Required tool not found on PATH: $tool. .NET 8 SDK, Docker Desktop, Node 20 LTS are expected."
    }
}

$dockerServer = docker version --format "{{.Server.Version}}" 2>$null
if (-not $dockerServer) {
    throw "Docker daemon not reachable. Start Docker Desktop first."
}

$repoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $repoRoot
$origBranch = $null
try {
    $origBranch = Invoke-Git rev-parse --abbrev-ref HEAD
    Write-Host "Repo:       $repoRoot"
    Write-Host "Branch was: $origBranch"
    Write-Host "Target:     $Branch"
    Write-Host "Image:      ${ImageName}:$ImageTag"
    Write-Host ""

    # --- Worktree hygiene ---
    $dirty = (git status --porcelain) -join "`n"
    if ($dirty -and $origBranch -ne $Branch) {
        Write-Warning "Working tree has uncommitted changes - switching to '$Branch' may fail:"
        Write-Host $dirty
        $confirm = Read-Host "Continue anyway? (y/N)"
        if ($confirm -ne "y") { throw "Aborted by user." }
    }

    # --- Sync target branch ---
    if ($origBranch -ne $Branch) {
        Write-Host "Checking out '$Branch'..."
        Invoke-Git checkout $Branch
    }
    Write-Host "Fetching origin/$Branch..."
    Invoke-Git fetch origin $Branch
    Invoke-Git merge --ff-only "origin/$Branch"

    # --- Pull deps base image so we don't silently reuse a stale local copy ---
    Write-Host "Pulling base deps image: $DepsImage"
    docker pull $DepsImage
    if ($LASTEXITCODE -ne 0) { throw "docker pull failed for $DepsImage" }

    # --- Stage the HSM Agent: pinned release by default (mirrors CI, #1298); -IncludeAgent builds
    # --- it from source instead (dev override; Windows-only, needs vcpkg).
    $agentDir = Join-Path $repoRoot "src/server/HSMServer/wwwroot/agent"
    if ($IncludeAgent) {
        if (-not $env:VCPKG_ROOT) {
            throw "-IncludeAgent requires VCPKG_ROOT env var pointing to a vcpkg checkout."
        }
        if (-not (Test-Tool "cmake")) {
            throw "-IncludeAgent requires CMake on PATH."
        }
        Write-Host "Building HSM Agent from source into wwwroot (vcpkg + curl)..."
        # The agent trusts the test release key (#2117): a build from source is no release, and what a
        # release lane signs is signed with the private half of keys/hsm-release-1.pub.pem.
        $releaseKey = Join-Path $repoRoot "keys/test/hsm-release-test.pub.pem"
        cmake -S src/agent -B build/agent "-DCMAKE_TOOLCHAIN_FILE=$env:VCPKG_ROOT/scripts/buildsystems/vcpkg.cmake" "-DHSM_AGENT_RELEASE_PUBLIC_KEY=$releaseKey"
        if ($LASTEXITCODE -ne 0) { throw "cmake configure failed" }
        cmake --build build/agent --config Release --parallel
        if ($LASTEXITCODE -ne 0) { throw "cmake build failed" }
        $exe = Get-ChildItem -Recurse -Path build/agent -Filter hsm-agent.exe | Select-Object -First 1
        if (-not $exe) { throw "hsm-agent.exe not found after build" }
        New-Item -ItemType Directory -Force -Path $agentDir | Out-Null
        Copy-Item $exe.FullName -Destination (Join-Path $agentDir "hsm-agent.exe") -Force
        # Same pairing CI enforces: the staged version must describe the staged exe, or the update
        # directive on the data path advertises a version nobody has (#1266).
        $match = Select-String -Path src/agent/CMakeLists.txt -Pattern 'project\(HsmAgent VERSION ([0-9][^\s)]*)' | Select-Object -First 1
        if (-not $match) { throw "could not parse 'project(HsmAgent VERSION ...)' from src/agent/CMakeLists.txt" }
        $agentVersion = $match.Matches[0].Groups[1].Value
        Set-Content -Path (Join-Path $agentDir "version.txt") -Value $agentVersion -NoNewline -Encoding ascii
        Write-Host "Staged agent $agentVersion (built from source): $($exe.FullName)"
        Write-Host "Built from source, so staged without a release signature (#2117): its bundle's install script takes it only with HSM_AGENT_ALLOW_UNSIGNED=1 set, and --update installs nothing from it."
    } else {
        # Same source of truth as server-build.yml: download the release named by the pin file and
        # verify its checksum and its release signature, so the local image carries the exact released
        # bytes, with the .sig the server hands on (#2117).
        $pin = (Get-Content (Join-Path $repoRoot "src/server/HSMServer/agent-release.txt") -Raw).Trim()
        if (-not (Test-Tool "gh")) {
            Write-Warning "gh CLI not found — cannot download pinned agent release agent-v$pin; /api/agent/installer will 503. Install gh (and 'gh auth login') or pass -IncludeAgent."
        } else {
            Write-Host "Downloading pinned agent release agent-v$pin ..."
            New-Item -ItemType Directory -Force -Path $agentDir | Out-Null
            # Explicit repo: the release lives upstream, and gh must not resolve a fork's origin instead.
            gh release download "agent-v$pin" --repo SoftFx/Hierarchical-Sensor-Monitoring -p hsm-agent.exe -p hsm-agent.exe.sha256 -p hsm-agent.exe.sig -D $agentDir --clobber
            if ($LASTEXITCODE -ne 0) { throw "gh release download agent-v$pin failed — does the release exist, does it carry hsm-agent.exe.sig (#2117), and is gh authenticated?" }
            $shaFile = Join-Path $agentDir "hsm-agent.exe.sha256"
            $expected = ((Get-Content $shaFile -Raw).Trim() -split '\s+')[0]
            $actual = (Get-FileHash (Join-Path $agentDir "hsm-agent.exe") -Algorithm SHA256).Hash.ToLowerInvariant()
            if ($expected -ne $actual) { throw "sha256 mismatch for agent-v${pin}: release says $expected, file is $actual" }
            Remove-Item $shaFile
            Assert-ReleaseSignature (Join-Path $agentDir "hsm-agent.exe")
            Set-Content -Path (Join-Path $agentDir "version.txt") -Value $pin -NoNewline -Encoding ascii
            Write-Host "Staged agent $pin (sha256 $actual)"
        }
    }

    # --- Stage the HSM Linux probe .deb pinned in probe-release.txt (mirrors CI, #1424). An empty pin
    # --- means no probe-v* release exists yet: skip, and /api/agent/linux-installer answers 503.
    $probeDir = Join-Path $repoRoot "src/server/HSMServer/wwwroot/probe"
    $probePinFile = Join-Path $repoRoot "src/server/HSMServer/probe-release.txt"
    $probePin = if (Test-Path $probePinFile) { (Get-Content $probePinFile -Raw) -replace '\s', '' } else { '' }
    if (-not $probePin) {
        Write-Host "No Linux probe release pinned (probe-release.txt is empty); skipping probe staging."
    } elseif (-not (Test-Tool "gh")) {
        Write-Warning "gh CLI not found — cannot download pinned probe release probe-v$probePin; /api/agent/linux-installer will 503. Install gh and 'gh auth login'."
    } else {
        Write-Host "Downloading pinned Linux probe release probe-v$probePin ..."
        New-Item -ItemType Directory -Force -Path $probeDir | Out-Null
        Get-ChildItem -Path $probeDir -Filter "hsm-linux-probe_*.deb*" -File | Remove-Item -Force
        gh release download "probe-v$probePin" --repo SoftFx/Hierarchical-Sensor-Monitoring -p "hsm-linux-probe_*.deb" -p "hsm-linux-probe_*.deb.sha256" -p "hsm-linux-probe_*.deb.sig" -D $probeDir --clobber
        if ($LASTEXITCODE -ne 0) { throw "gh release download probe-v$probePin failed — does the release exist, does it carry the .deb's .sig (#2117), and is gh authenticated?" }
        $debs = @(Get-ChildItem -Path $probeDir -Filter "hsm-linux-probe_*.deb" -File)
        if ($debs.Count -ne 1) { throw "probe-v$probePin must carry exactly one hsm-linux-probe_*.deb, found $($debs.Count)" }
        # Same check as scripts/stage-linux-probe.sh: the asset must be the version the pin names.
        if (-not $debs[0].Name.StartsWith("hsm-linux-probe_${probePin}_")) { throw "probe-v$probePin carries $($debs[0].Name), expected hsm-linux-probe_${probePin}_<arch>.deb" }
        $probeShaFile = "$($debs[0].FullName).sha256"
        if (-not (Test-Path $probeShaFile)) { throw "probe-v$probePin has no $($debs[0].Name).sha256" }
        $expected = ((Get-Content $probeShaFile -Raw).Trim() -split '\s+')[0].ToLowerInvariant()
        $actual = (Get-FileHash $debs[0].FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($expected -ne $actual) { throw "sha256 mismatch for probe-v${probePin}: release says $expected, file is $actual" }
        Remove-Item $probeShaFile
        Assert-ReleaseSignature $debs[0].FullName
        Write-Host "Staged Linux probe $probePin (sha256 $actual): $($debs[0].Name)"
    }

    # --- Publish server to a folder, then build the image with plain `docker build` ---
    # We avoid the SDK's DefaultContainer profile because its HTTP base-image fetch
    # breaks on Windows Docker Desktop (docker-credential-desktop / CONTAINER1008).
    $publishDir = Join-Path (Join-Path $repoRoot "build") "local-publish"
    if (Test-Path $publishDir) {
        Remove-Item -Recurse -Force $publishDir
    }

    Write-Host "Publishing $ServerProject to $publishDir ..."
    dotnet publish $ServerProject `
        -c Release `
        --os linux --arch x64 `
        -o $publishDir
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

    $dockerfile = Join-Path (Join-Path (Join-Path $repoRoot "docker_scripts") "HSMserver") "Dockerfile.local"
    if (-not (Test-Path $dockerfile)) {
        throw "Missing Dockerfile: $dockerfile"
    }

    Write-Host "Building Docker image ${ImageName}:$ImageTag ..."
    docker build -t "${ImageName}:${ImageTag}" -f $dockerfile $publishDir
    if ($LASTEXITCODE -ne 0) { throw "docker build failed with exit code $LASTEXITCODE" }

    # The image HEALTHCHECK (#1465) is one final layer, built from the same Dockerfile the CI lane
    # uses, so the local image is health-identical to the published one. The SDK's container
    # publishing cannot emit a HEALTHCHECK, which is why neither path gets it for free.
    $healthDir = Split-Path -Parent $dockerfile
    $healthDockerfile = Join-Path $healthDir "Dockerfile.healthcheck"
    if (-not (Test-Path $healthDockerfile)) {
        throw "Missing Dockerfile: $healthDockerfile"
    }

    Write-Host "Adding HEALTHCHECK layer to ${ImageName}:$ImageTag ..."
    docker build -t "${ImageName}:${ImageTag}" --build-arg "BASE_IMAGE=${ImageName}:${ImageTag}" -f $healthDockerfile $healthDir
    if ($LASTEXITCODE -ne 0) { throw "healthcheck layer build failed with exit code $LASTEXITCODE" }

    Write-Host ""
    Write-Host "Built: ${ImageName}:$ImageTag" -ForegroundColor Green

    # Build the proxy from this checkout too. The published versioned image may not exist yet on a
    # feature branch, and local validation must exercise the Caddyfile and modules being changed.
    $localCaddyImage = "hsm-caddy:local"
    Write-Host "Building bundled Caddy image $localCaddyImage ..."
    docker build -t $localCaddyImage (Join-Path $repoRoot "caddy")
    if ($LASTEXITCODE -ne 0) { throw "docker build failed for $localCaddyImage with exit code $LASTEXITCODE" }

    if ($NoRun) {
        Write-Host "-NoRun set - skipping docker compose up."
        return
    }

    # --- Ensure volume mount dirs exist (otherwise Docker creates them as root) ---
    foreach ($vol in @("Logs", "Config", "Databases", "DatabasesBackups", "CaddyData", "CaddyCertificates")) {
        New-Item -ItemType Directory -Force -Path (Join-Path $repoRoot $vol) | Out-Null
    }

    # --- Local compose override pins the image tag without touching committed docker-compose.yml ---
    # The `!override` tag below needs Docker Compose v2.24.4+.
    $composeVersionText = docker compose version --short 2>$null
    if (-not $composeVersionText) { throw "docker compose is not available. Is Docker running?" }
    $composeVersion = [version](("$composeVersionText.0" -replace '^v', '') -replace '[^0-9.].*$', '')
    if ($composeVersion -lt [version]"2.24.4") { throw "Docker Compose v2.24.4+ is required (found $composeVersion)." }

    $overridePath = Join-Path $repoRoot "docker-compose.local.yml"
    @"
# Auto-generated by scripts/local-docker-build.ps1. Safe to delete; not committed (see .gitignore).
services:
  app:
    image: '${ImageName}:${ImageTag}'
  caddy:
    image: '$localCaddyImage'
    pull_policy: never
    ports: !override
      - '127.0.0.1:443:443'
"@ | Set-Content -Path $overridePath -Encoding utf8


    # docker-compose.yml requires HSM_DOMAIN and HSM_CERTIFICATE; a local run is https://localhost with Caddy's
    # internal CA, published on loopback only. Set for the compose calls below only, so it
    # does not leak into the caller's session and shadow a repo-root .env later. While they
    # run it also takes precedence over a repo-root .env (shell beats .env in Compose).
    $script:origHsmDomain = $env:HSM_DOMAIN
    $script:origHsmCertificate = $env:HSM_CERTIFICATE
    if (-not $env:HSM_DOMAIN) { $env:HSM_DOMAIN = "localhost" }
    if (-not $env:HSM_CERTIFICATE) { $env:HSM_CERTIFICATE = "self-signed" }

    # --- Stop any existing project containers, then start fresh ---
    Write-Host "Stopping any existing hsm-server container..."
    docker compose -f docker-compose.yml -f docker-compose.local.yml down --remove-orphans 2>$null | Out-Null

    Write-Host "Starting container..."
    docker compose -f docker-compose.yml -f docker-compose.local.yml up -d
    if ($LASTEXITCODE -ne 0) { throw "docker compose up failed." }

    Write-Host ""
    Write-Host "HSM Server is running:" -ForegroundColor Green
    Write-Host "  Web UI + Sensor API:  https://localhost (port 443)"
    Write-Host "  Logs:        $repoRoot\Logs"
    Write-Host "  Stop:        `$env:HSM_DOMAIN='localhost'; `$env:HSM_CERTIFICATE='self-signed'; docker compose -f docker-compose.yml -f docker-compose.local.yml down"
    Write-Host "  Proxy logs:  `$env:HSM_DOMAIN='localhost'; `$env:HSM_CERTIFICATE='self-signed'; docker compose -f docker-compose.yml -f docker-compose.local.yml logs -f caddy"
}
finally {
    # HSM_DOMAIN was set for the compose calls only: restore the caller's value on every path.
    if (Test-Path variable:script:origHsmDomain) {
        if ($null -eq $script:origHsmDomain) { Remove-Item Env:HSM_DOMAIN -ErrorAction Ignore } else { $env:HSM_DOMAIN = $script:origHsmDomain }
        if ($null -eq $script:origHsmCertificate) { Remove-Item Env:HSM_CERTIFICATE -ErrorAction Ignore } else { $env:HSM_CERTIFICATE = $script:origHsmCertificate }
    }

    if (-not $StayOnBranch -and $origBranch -and $origBranch -ne $Branch) {
        Write-Host "Returning to original branch '$origBranch'..."
        try { Invoke-Git checkout $origBranch } catch { Write-Warning $_ }
    }
    Pop-Location
}
