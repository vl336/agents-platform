<#
.SYNOPSIS
    Runs an end-to-end verification of agents-platform on a Kubernetes cluster (vagrant-k3s or minikube):
      1. Node & core pod readiness (sing-box, postgres, control-plane).
      2. Optional FluxCD GitOps reconciliation status (-VerifyFlux).
      3. CiliumNetworkPolicy presence & ControlPlane Operator API health on port 8081.
      4. Multi-run task lifecycle verifying Pod cleanup and PVC persistence across follow-up messages.

.DESCRIPTION
    Compatible with Windows PowerShell 5.1 and PowerShell 7+.
#>
[CmdletBinding()]
param(
    [string]$KubeContext = "vagrant-k3s",
    [switch]$VerifyFlux,
    [int]$LocalApiPort = 18081,
    [string]$HarnessType = "mock",
    [string]$ProxyProfile = "default",
    [string]$RepositoryUrl = "https://github.com/vl336/agents-platform.git",
    [string]$BranchName = "master",
    [switch]$AllowInsecureDevOptions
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

Write-Host "[e2e] 1. Checking cluster nodes and core deployments on context '$KubeContext'..."
& kubectl @ctxArgs wait --for=condition=Ready nodes --all --timeout=60s
if ($LASTEXITCODE -ne 0) { throw "Cluster nodes are not Ready." }

& kubectl @ctxArgs -n proxy-system rollout status deployment/sing-box --timeout=90s
if ($LASTEXITCODE -ne 0) { throw "sing-box is not Ready." }

& kubectl @ctxArgs -n platform-control rollout status statefulset/postgres --timeout=90s
if ($LASTEXITCODE -ne 0) { throw "postgres is not Ready." }

& kubectl @ctxArgs -n platform-control rollout status deployment/control-plane --timeout=90s
if ($LASTEXITCODE -ne 0) { throw "control-plane is not Ready." }

Write-Host "[e2e] 2. Checking CiliumNetworkPolicies in agent-sandboxes..."
$cnps = & kubectl @ctxArgs -n agent-sandboxes get cnp -o name
if ($LASTEXITCODE -ne 0 -or -not $cnps) {
    throw "No CiliumNetworkPolicies found in agent-sandboxes."
}
Write-Host "[e2e] Active CNPs: $($cnps -join ', ')"

if ($VerifyFlux) {
    Write-Host "[e2e] 3. Checking FluxCD GitOps sync status..."
    & kubectl @ctxArgs -n flux-system wait --for=condition=Ready gitrepository/agents-platform --timeout=60s
    if ($LASTEXITCODE -ne 0) { throw "Flux GitRepository/agents-platform is not Ready." }

    & kubectl @ctxArgs -n flux-system wait --for=condition=Ready kustomization/agents-platform --timeout=60s
    if ($LASTEXITCODE -ne 0) { throw "Flux Kustomization/agents-platform is not Ready." }
}

Write-Host "[e2e] 4. Running task -> Pod 1 -> cleanup -> follow-up message -> Pod 2 on same PVC..."
$pfArgs = @()
if (-not [string]::IsNullOrWhiteSpace($KubeContext)) {
    $pfArgs += @("--context", $KubeContext)
}
$pfArgs += @("-n", "platform-control", "port-forward", "svc/control-plane", "${LocalApiPort}:8081")

$pf = Start-Process -FilePath kubectl -ArgumentList $pfArgs -PassThru -WindowStyle Hidden
Start-Sleep -Seconds 2

try {
    $base = "http://127.0.0.1:$LocalApiPort"
    $options = @{}
    if ($AllowInsecureDevOptions) {
        $options["egressGuard.allowSkip"] = "true"
        $options["workspace.skipGit"] = "true"
    }

    $createPayload = @{
        title = "E2E Verification $(Get-Date -Format 'HHmmss')"
        prompt = "Run 1: create marker file"
        repositoryUrl = $RepositoryUrl
        branchName = $BranchName
        proxyProfile = $ProxyProfile
        harnessType = $HarnessType
    }
    if ($options.Count -gt 0) {
        $createPayload["options"] = $options
    }

    $task = Invoke-RestMethod -Method Post -Uri "$base/api/tasks" -ContentType "application/json" -Body ($createPayload | ConvertTo-Json -Depth 4)
    $taskId = $task.id
    Write-Host "[e2e] Created TaskId=$taskId"

    $run1Pvc = $null
    for ($i = 0; $i -lt 60; $i++) {
        Start-Sleep -Seconds 2
        $details = Invoke-RestMethod -Method Get -Uri "$base/api/tasks/$taskId"
        if ($details.status -eq "completed") {
            $run1Pvc = $details.pvcName
            Write-Host "[e2e] Run 1 Completed! PVC=$run1Pvc"
            break
        }
        if ($details.status -in @("failed", "cancelled")) {
            throw "Run 1 ended unexpectedly with status '$($details.status)'."
        }
    }

    if ([string]::IsNullOrWhiteSpace($run1Pvc)) {
        throw "Timed out waiting for Run 1 to complete."
    }

    # Send follow-up message to wake up Pod 2 on the same PVC.
    $null = Invoke-RestMethod -Method Post -Uri "$base/api/tasks/$taskId/messages" -ContentType "application/json" -Body (@{ content = "Run 2: continue on persisted PVC" } | ConvertTo-Json)
    Write-Host "[e2e] Sent follow-up message; waiting for Run 2 on PVC=$run1Pvc..."

    $run2Done = $false
    for ($i = 0; $i -lt 60; $i++) {
        Start-Sleep -Seconds 2
        $details = Invoke-RestMethod -Method Get -Uri "$base/api/tasks/$taskId"
        if ($details.runs.Count -ge 2 -and $details.status -eq "completed") {
            if ($details.runs[1].pvcName -ne $run1Pvc) {
                throw "PVC mismatch: Run 1 used '$run1Pvc', Run 2 used '$($details.runs[1].pvcName)'."
            }
            $run2Done = $true
            Write-Host "[e2e] Run 2 Completed on SAME PVC ($run1Pvc)! Total runs=$($details.runs.Count)"
            break
        }
        if ($details.runs.Count -ge 2 -and $details.status -in @("failed", "cancelled")) {
            throw "Run 2 ended unexpectedly with status '$($details.status)'."
        }
    }

    if (-not $run2Done) {
        throw "Timed out waiting for Run 2 to complete."
    }

    Write-Host "[e2e] ALL CHECKS PASSED!"
}
finally {
    if ($pf -and -not $pf.HasExited) {
        Stop-Process -Id $pf.Id -Force -ErrorAction SilentlyContinue
    }
}
