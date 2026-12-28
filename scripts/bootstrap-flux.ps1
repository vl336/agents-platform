<#
.SYNOPSIS
    Installs FluxCD (pinned release) into a Kubernetes cluster (vagrant-k3s or minikube),
    optionally configures Git authentication (PAT file / env or SSH deploy key), and enables
    GitOps sync for infra/clusters/<ClusterOverlay>.

.DESCRIPTION
    Compatible with Windows PowerShell 5.1 and PowerShell 7+.
    Never prints credentials or secret values to stdout and never passes tokens on kubectl CLI args.
#>
[CmdletBinding()]
param(
    [string]$KubeContext = "vagrant-k3s",
    [ValidateSet("vagrant-k3s", "minikube")]
    [string]$ClusterOverlay = "vagrant-k3s",
    [string]$FluxVersion = "v2.4.0",
    [string]$GitUsername = "git",
    [string]$GitTokenFile = "",
    [string]$DeployKeyPath = "",
    [string]$KnownHostsPath = "",
    [string]$GitUrl = "",
    [switch]$SkipWait
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

function Invoke-KubectlApplyYaml {
    param(
        [string[]]$ContextArgs,
        [string[]]$YamlLines
    )

    $prevEncoding = $OutputEncoding
    try {
        $OutputEncoding = [System.Text.UTF8Encoding]::new($false)
        $YamlLines | & kubectl @ContextArgs apply --server-side --force-conflicts -f -
        if ($LASTEXITCODE -ne 0) {
            throw "kubectl apply failed (exit code $LASTEXITCODE)."
        }
    }
    finally {
        $OutputEncoding = $prevEncoding
    }
}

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

# Resolve optional private-repository credentials without passing plaintext tokens on CLI args.
$envToken = $env:FLUX_GIT_TOKEN
$useHttpsToken = (-not [string]::IsNullOrWhiteSpace($GitTokenFile)) -or (-not [string]::IsNullOrWhiteSpace($envToken))
$useDeployKey = -not [string]::IsNullOrWhiteSpace($DeployKeyPath)

if ($useHttpsToken -and $useDeployKey) {
    throw "Specify either HTTPS token (-GitTokenFile / FLUX_GIT_TOKEN) or SSH (-DeployKeyPath), not both."
}

$authConfigured = $false
if ($useHttpsToken) {
    $tokenValue = if (-not [string]::IsNullOrWhiteSpace($GitTokenFile)) {
        if (-not (Test-Path -LiteralPath $GitTokenFile -PathType Leaf)) {
            throw "Git token file not found: '$GitTokenFile'."
        }
        ([System.IO.File]::ReadAllText((Resolve-Path -LiteralPath $GitTokenFile).Path, [System.Text.Encoding]::UTF8)).Trim()
    }
    else {
        $envToken.Trim()
    }

    if ([string]::IsNullOrWhiteSpace($tokenValue)) {
        throw "Resolved Git token is empty."
    }

    $tempEnv = Join-Path ([System.IO.Path]::GetTempPath()) ("flux-auth-" + [Guid]::NewGuid().ToString("N") + ".env")
    try {
        [System.IO.File]::WriteAllText(
            $tempEnv,
            "username=$GitUsername`npassword=$tokenValue`n",
            [System.Text.UTF8Encoding]::new($false))

        Write-Host "[flux-bootstrap] Applying HTTPS PAT secret 'flux-git-auth' in flux-system..."
        $secretYaml = & kubectl @ctxArgs -n flux-system create secret generic flux-git-auth `
            "--from-env-file=$tempEnv" `
            --dry-run=client -o yaml
        if ($LASTEXITCODE -ne 0) { throw "Failed to render flux-git-auth secret." }
        Invoke-KubectlApplyYaml -ContextArgs $ctxArgs -YamlLines $secretYaml
        $authConfigured = $true
    }
    finally {
        if (Test-Path -LiteralPath $tempEnv) {
            try {
                $len = (Get-Item -LiteralPath $tempEnv).Length
                if ($len -gt 0) {
                    [System.IO.File]::WriteAllBytes($tempEnv, (New-Object byte[] $len))
                }
            }
            catch { }
            Remove-Item -LiteralPath $tempEnv -Force -ErrorAction SilentlyContinue
        }
    }
}
elseif ($useDeployKey) {
    if (-not (Test-Path -LiteralPath $DeployKeyPath -PathType Leaf)) {
        throw "Deploy key file not found: '$DeployKeyPath'."
    }
    if ([string]::IsNullOrWhiteSpace($KnownHostsPath) -or -not (Test-Path -LiteralPath $KnownHostsPath -PathType Leaf)) {
        throw "Flux SSH deploy keys require -KnownHostsPath pointing to a valid known_hosts file (e.g. from ssh-keyscan github.com)."
    }

    Write-Host "[flux-bootstrap] Applying SSH deploy key secret 'flux-git-auth' in flux-system..."
    $secretYaml = & kubectl @ctxArgs -n flux-system create secret generic flux-git-auth `
        "--from-file=identity=$DeployKeyPath" `
        "--from-file=known_hosts=$KnownHostsPath" `
        --dry-run=client -o yaml
    if ($LASTEXITCODE -ne 0) { throw "Failed to render SSH flux-git-auth secret." }
    Invoke-KubectlApplyYaml -ContextArgs $ctxArgs -YamlLines $secretYaml
    $authConfigured = $true
}

$repoRoot = Split-Path -Parent $PSScriptRoot
$fluxOverlayPath = Join-Path $repoRoot (Join-Path "infra" (Join-Path "clusters" (Join-Path $ClusterOverlay "flux-system")))
if (-not (Test-Path -LiteralPath $fluxOverlayPath -PathType Container)) {
    throw "Flux overlay directory not found: '$fluxOverlayPath'."
}

Write-Host "[flux-bootstrap] Applying Flux GitRepository & Kustomization from '$fluxOverlayPath'..."
& kubectl @ctxArgs apply -k $fluxOverlayPath
if ($LASTEXITCODE -ne 0) {
    throw "Failed to apply Flux overlay '$fluxOverlayPath'."
}

if ($authConfigured -or -not [string]::IsNullOrWhiteSpace($GitUrl)) {
    $patchSpec = @{}
    if ($authConfigured) {
        $patchSpec["secretRef"] = @{ name = "flux-git-auth" }
    }
    if (-not [string]::IsNullOrWhiteSpace($GitUrl)) {
        $patchSpec["url"] = $GitUrl.Trim()
    }
    elseif ($useDeployKey) {
        $patchSpec["url"] = "ssh://git@github.com/vl336/agents-platform.git"
    }

    $patchJson = (@{ spec = $patchSpec } | ConvertTo-Json -Compress -Depth 4)
    $tempPatch = Join-Path ([System.IO.Path]::GetTempPath()) ("flux-patch-" + [Guid]::NewGuid().ToString("N") + ".json")
    try {
        [System.IO.File]::WriteAllText($tempPatch, $patchJson, [System.Text.UTF8Encoding]::new($false))
        Write-Host "[flux-bootstrap] Patching GitRepository/agents-platform..."
        & kubectl @ctxArgs -n flux-system patch gitrepository/agents-platform --type=merge --patch-file $tempPatch
        if ($LASTEXITCODE -ne 0) { throw "Failed to patch GitRepository/agents-platform." }
    }
    finally {
        if (Test-Path -LiteralPath $tempPatch) {
            Remove-Item -LiteralPath $tempPatch -Force -ErrorAction SilentlyContinue
        }
    }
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
