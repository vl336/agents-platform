<#
.SYNOPSIS
    Installs FluxCD (pinned release) into a Kubernetes cluster (vagrant-k3s or minikube),
    optionally configures Git authentication (PAT or SSH deploy key), and enables GitOps sync
    for infra/clusters/<ClusterOverlay>.

.DESCRIPTION
    Compatible with Windows PowerShell 5.1 and PowerShell 7+.
    Never prints credentials or secret values to stdout.
#>
[CmdletBinding()]
param(
    [string]$KubeContext = "vagrant-k3s",
    [ValidateSet("vagrant-k3s", "minikube")]
    [string]$ClusterOverlay = "vagrant-k3s",
    [string]$FluxVersion = "v2.4.0",
    [string]$GitUsername = "git",
    [string]$GitToken = "",
    [string]$DeployKeyPath = "",
    [string]$KnownHostsPath = "",
    [switch]$SkipWait
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

if (-not (Get-Command kubectl -ErrorAction SilentlyContinue)) {
    throw "kubectl was not found in PATH."
}

$ctxArgs = @()
if (-not [string]::IsNullOrWhiteSpace($KubeContext)) {
    $ctxArgs = @("--context", $KubeContext)
}

Write-Host "[flux-bootstrap] Installing FluxCD ${FluxVersion} on context '$KubeContext'..."
$installUrl = "https://github.com/fluxcd/flux2/releases/download/$FluxVersion/install.yaml"
& kubectl @ctxArgs apply --server-side -f $installUrl
if ($LASTEXITCODE -ne 0) {
    throw "Failed to install FluxCD manifests from $installUrl."
}

Write-Host "[flux-bootstrap] Waiting for FluxCD controllers in flux-system..."
foreach ($deploy in @("source-controller", "kustomize-controller")) {
    & kubectl @ctxArgs -n flux-system rollout status "deployment/$deploy" --timeout=180s
    if ($LASTEXITCODE -ne 0) {
        throw "FluxCD controller '$deploy' failed to become ready."
    }
}

# Optional private-repository authentication secret (never committed to Git).
if (-not [string]::IsNullOrWhiteSpace($GitToken) -and -not [string]::IsNullOrWhiteSpace($DeployKeyPath)) {
    throw "Specify either -GitToken or -DeployKeyPath, not both."
}

if (-not [string]::IsNullOrWhiteSpace($GitToken)) {
    Write-Host "[flux-bootstrap] Applying HTTPS PAT secret 'flux-git-auth' in flux-system..."
    $secretYaml = & kubectl @ctxArgs -n flux-system create secret generic flux-git-auth `
        "--from-literal=username=$GitUsername" `
        "--from-literal=password=$GitToken" `
        --dry-run=client -o yaml
    if ($LASTEXITCODE -ne 0) { throw "Failed to render flux-git-auth secret." }
    $secretYaml | & kubectl @ctxArgs apply --server-side --force-conflicts -f -
    if ($LASTEXITCODE -ne 0) { throw "Failed to apply flux-git-auth secret." }
}
elseif (-not [string]::IsNullOrWhiteSpace($DeployKeyPath)) {
    if (-not (Test-Path -LiteralPath $DeployKeyPath -PathType Leaf)) {
        throw "Deploy key file not found: '$DeployKeyPath'."
    }

    $createArgs = @(
        "-n", "flux-system",
        "create", "secret", "generic", "flux-git-auth",
        "--from-file=identity=$DeployKeyPath"
    )
    if (-not [string]::IsNullOrWhiteSpace($KnownHostsPath)) {
        if (-not (Test-Path -LiteralPath $KnownHostsPath -PathType Leaf)) {
            throw "known_hosts file not found: '$KnownHostsPath'."
        }
        $createArgs += "--from-file=known_hosts=$KnownHostsPath"
    }

    Write-Host "[flux-bootstrap] Applying SSH deploy key secret 'flux-git-auth' in flux-system..."
    $secretYaml = & kubectl @ctxArgs @createArgs --dry-run=client -o yaml
    if ($LASTEXITCODE -ne 0) { throw "Failed to render SSH flux-git-auth secret." }
    $secretYaml | & kubectl @ctxArgs apply --server-side --force-conflicts -f -
    if ($LASTEXITCODE -ne 0) { throw "Failed to apply SSH flux-git-auth secret." }
}

$fluxOverlayPath = Join-Path "infra" (Join-Path "clusters" (Join-Path $ClusterOverlay "flux-system"))
if (-not (Test-Path -LiteralPath $fluxOverlayPath -PathType Container)) {
    throw "Flux overlay directory not found: '$fluxOverlayPath'."
}

Write-Host "[flux-bootstrap] Applying Flux GitRepository & Kustomization from '$fluxOverlayPath'..."
& kubectl @ctxArgs apply -k $fluxOverlayPath
if ($LASTEXITCODE -ne 0) {
    throw "Failed to apply Flux overlay '$fluxOverlayPath'."
}

if (-not $SkipWait) {
    Write-Host "[flux-bootstrap] Waiting for GitRepository/agents-platform and Kustomization/agents-platform to reconcile..."
    & kubectl @ctxArgs -n flux-system wait --for=condition=Ready gitrepository/agents-platform --timeout=120s
    if ($LASTEXITCODE -ne 0) { throw "GitRepository/agents-platform did not become Ready." }

    & kubectl @ctxArgs -n flux-system wait --for=condition=Ready kustomization/agents-platform --timeout=300s
    if ($LASTEXITCODE -ne 0) { throw "Kustomization/agents-platform did not become Ready." }

    Write-Host "[flux-bootstrap] FluxCD GitOps sync is Ready!"
    & kubectl @ctxArgs -n flux-system get gitrepositories,kustomizations
}
