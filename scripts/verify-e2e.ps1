<#
.SYNOPSIS
    Runs an end-to-end verification of agents-platform on a Kubernetes cluster (vagrant-k3s or minikube):
      1. Node & core pod readiness (sing-box, postgres, control-plane).
      2. Optional FluxCD GitOps reconciliation status (-VerifyFlux).
      3. CiliumNetworkPolicy presence & ControlPlane Operator API health on port 8081.
      4. Multi-run task lifecycle verifying Pod 1 deletion, PVC persistence, and Pod 2 reuse of the same PVC.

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
$cnps = @(& kubectl @ctxArgs -n agent-sandboxes get cnp -o name)
if ($LASTEXITCODE -ne 0 -or $cnps.Count -eq 0) {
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

try {
    # Wait up to 10s for kubectl port-forward to accept TCP connections.
    $pfReady = $false
    for ($i = 0; $i -lt 20; $i++) {
        if ($pf.HasExited) {
            throw "kubectl port-forward exited prematurely with code $($pf.ExitCode)."
        }

        try {
            $tcp = New-Object System.Net.Sockets.TcpClient
            $tcp.Connect("127.0.0.1", $LocalApiPort)
            $tcp.Close()
            $pfReady = $true
            break
        }
        catch {
            Start-Sleep -Milliseconds 500
        }
    }

    if (-not $pfReady) {
        throw "Timed out waiting for kubectl port-forward on 127.0.0.1:$LocalApiPort."
    }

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
    $run1Pod = $null
    for ($i = 0; $i -lt 60; $i++) {
        Start-Sleep -Seconds 2
        $details = Invoke-RestMethod -Method Get -Uri "$base/api/tasks/$taskId"
        $runs = @($details.runs)
        if ($runs.Count -ge 1 -and $runs[0].status -eq "completed") {
            $run1Pvc = $runs[0].pvcName
            $run1Pod = $runs[0].podName
            Write-Host "[e2e] Run 1 Completed! Pod=$run1Pod PVC=$run1Pvc"
            break
        }
        if ($runs.Count -ge 1 -and $runs[0].status -in @("failed", "cancelled", "timedOut", "timed_out")) {
            throw "Run 1 ended unexpectedly with status '$($runs[0].status)'."
        }
    }

    if ([string]::IsNullOrWhiteSpace($run1Pvc) -or [string]::IsNullOrWhiteSpace($run1Pod)) {
        throw "Timed out waiting for Run 1 to complete."
    }

    # Verify Pod 1 is deleted in Kubernetes while the task PVC persists.
    $pod1Deleted = $false
    for ($i = 0; $i -lt 30; $i++) {
        $existingPod = & kubectl @ctxArgs -n agent-sandboxes get pod $run1Pod --ignore-not-found -o name
        if ($LASTEXITCODE -eq 0 -and [string]::IsNullOrWhiteSpace(($existingPod -join ""))) {
            $pod1Deleted = $true
            break
        }
        Start-Sleep -Seconds 1
    }
    if (-not $pod1Deleted) {
        throw "Pod 1 '$run1Pod' was not cleaned up after Run 1 completion."
    }

    & kubectl @ctxArgs -n agent-sandboxes get pvc $run1Pvc | Out-Null
    if ($LASTEXITCODE -ne 0) {
        throw "Expected PVC '$run1Pvc' to persist in agent-sandboxes after Pod 1 cleanup."
    }
    Write-Host "[e2e] Verified Pod 1 '$run1Pod' deleted and PVC '$run1Pvc' persisted."

    # Send follow-up message to wake up Pod 2 on the same PVC.
    $null = Invoke-RestMethod -Method Post -Uri "$base/api/tasks/$taskId/messages" -ContentType "application/json" -Body (@{ content = "Run 2: continue on persisted PVC" } | ConvertTo-Json)
    Write-Host "[e2e] Sent follow-up message; waiting for Run 2 on PVC=$run1Pvc..."

    $run2Done = $false
    for ($i = 0; $i -lt 60; $i++) {
        Start-Sleep -Seconds 2
        $details = Invoke-RestMethod -Method Get -Uri "$base/api/tasks/$taskId"
        $runs = @($details.runs)
        if ($runs.Count -ge 2 -and $runs[1].status -eq "completed") {
            if ($runs[1].pvcName -ne $run1Pvc) {
                throw "PVC mismatch: Run 1 used '$run1Pvc', Run 2 used '$($runs[1].pvcName)'."
            }
            if ($runs[1].podName -eq $run1Pod) {
                throw "Expected Run 2 to spawn a new Pod, but got the same Pod name '$run1Pod'."
            }
            $run2Done = $true
            Write-Host "[e2e] Run 2 Completed on new Pod '$($runs[1].podName)' with SAME PVC '$run1Pvc'! Total runs=$($runs.Count)"
            break
        }
        if ($runs.Count -ge 2 -and $runs[1].status -in @("failed", "cancelled", "timedOut", "timed_out")) {
            throw "Run 2 ended unexpectedly with status '$($runs[1].status)'."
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
