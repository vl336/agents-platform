<#
.SYNOPSIS
    Builds (optional) and imports local Docker images into the Vagrant k3s containerd store
    via `docker save` -> `vagrant upload` -> `sudo k3s ctr images import`.

.DESCRIPTION
    Compatible with Windows PowerShell 5.1 and PowerShell 7+.
    Imports:
      - agents-platform/control-plane:local
      - agents-platform/pod-runner-base:local
      - agents-platform/pod-runner-agy:local
    Optionally pulls & imports postgres:17.4-alpine (-IncludePostgres).
#>
[CmdletBinding()]
param(
    [switch]$Build,
    [switch]$IncludePostgres,
    [string[]]$Images = @(
        "agents-platform/control-plane:local",
        "agents-platform/pod-runner-base:local",
        "agents-platform/pod-runner-agy:local"
    )
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

foreach ($tool in @("docker", "vagrant")) {
    if (-not (Get-Command $tool -ErrorAction SilentlyContinue)) {
        throw "Required tool '$tool' was not found in PATH."
    }
}

$repoRoot = Split-Path -Parent $PSScriptRoot

if ($Build) {
    Write-Host "[k3s-images] Building local images from '$repoRoot'..."
    & docker build -f (Join-Path $repoRoot "src/PodRunner/Dockerfile") -t agents-platform/pod-runner-base:local $repoRoot
    if ($LASTEXITCODE -ne 0) { throw "Failed to build pod-runner-base:local." }

    & docker build -f (Join-Path $repoRoot "src/PodRunner/Dockerfile.agy") -t agents-platform/pod-runner-agy:local $repoRoot
    if ($LASTEXITCODE -ne 0) { throw "Failed to build pod-runner-agy:local." }

    & docker build -f (Join-Path $repoRoot "src/ControlPlane/Dockerfile") -t agents-platform/control-plane:local $repoRoot
    if ($LASTEXITCODE -ne 0) { throw "Failed to build control-plane:local." }
}

$targetImages = New-Object System.Collections.Generic.List[string]
foreach ($img in $Images) {
    $targetImages.Add($img)
}

if ($IncludePostgres) {
    Write-Host "[k3s-images] Ensuring postgres:17.4-alpine is present locally..."
    & docker pull postgres:17.4-alpine
    if ($LASTEXITCODE -ne 0) { throw "Failed to pull postgres:17.4-alpine." }
    $targetImages.Add("postgres:17.4-alpine")
}

$tempDir = Join-Path ([System.IO.Path]::GetTempPath()) ("k3s-images-" + [Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $tempDir -Force | Out-Null

Push-Location $repoRoot
try {
    foreach ($image in $targetImages) {
        $safeName = ($image -replace '[^a-zA-Z0-9._-]', '_') + ".tar"
        $tarPath = Join-Path $tempDir $safeName

        Write-Host "[k3s-images] Saving '$image' -> $tarPath"
        & docker save -o $tarPath $image
        if ($LASTEXITCODE -ne 0) { throw "docker save failed for '$image'." }

        Write-Host "[k3s-images] Importing '$image' into k3s containerd..."
        $remoteTar = "/tmp/$safeName"
        & vagrant upload $tarPath $remoteTar
        if ($LASTEXITCODE -ne 0) { throw "vagrant upload failed for '$image'." }

        & vagrant ssh -c "sudo k3s ctr images import '$remoteTar'; rc=`$?; rm -f '$remoteTar'; exit `$rc"
        if ($LASTEXITCODE -ne 0) { throw "k3s ctr images import failed for '$image'." }

        Remove-Item -LiteralPath $tarPath -Force -ErrorAction SilentlyContinue
    }

    Write-Host "[k3s-images] Loaded agents-platform images in k3s:"
    & vagrant ssh -c "sudo k3s ctr images ls -q | grep -E 'agents-platform|postgres' || true"
}
finally {
    Pop-Location
    Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue
}
