<#
.SYNOPSIS
    Idempotently creates or updates native Kubernetes Secrets for agents-platform
    from local files that are excluded from Git (.env and sing-box.config.json).

.DESCRIPTION
    Compatible with Windows PowerShell 5.1 and PowerShell 7+.
    Never prints secret values to stdout.
#>
[CmdletBinding()]
param(
    [string]$EnvFile = ".env",
    [string]$SingBoxConfigFile = "sing-box.config.json",
    [string]$ControlNamespace = "platform-control",
    [string]$ProxyNamespace = "proxy-system",
    [string]$ControlSecretName = "platform-control-secrets",
    [string]$SingBoxSecretName = "sing-box-config",
    [string]$KubeContext = ""
)

$ErrorActionPreference = "Stop"

function Invoke-KubectlApplySecret {
    param(
        [string[]]$CreateArgs
    )

    $baseArgs = @()
    if (-not [string]::IsNullOrWhiteSpace($KubeContext)) {
        $baseArgs += @("--context", $KubeContext)
    }

    $manifest = & kubectl @baseArgs create secret generic @CreateArgs --dry-run=client -o yaml
    if ($LASTEXITCODE -ne 0) {
        throw "Failed to render secret manifest with kubectl create secret (exit code $LASTEXITCODE)."
    }

    $manifest | & kubectl @baseArgs apply -f -
    if ($LASTEXITCODE -ne 0) {
        throw "Failed to apply secret manifest with kubectl apply (exit code $LASTEXITCODE)."
    }
}

function Read-DotEnvFile {
    param(
        [string]$Path
    )

    $values = [ordered]@{}
    foreach ($rawLine in [System.IO.File]::ReadAllLines($Path, [System.Text.Encoding]::UTF8)) {
        $line = $rawLine.Trim()
        if ([string]::IsNullOrEmpty($line) -or $line.StartsWith("#")) {
            continue
        }

        $eqIndex = $line.IndexOf("=")
        if ($eqIndex -lt 1) {
            throw "Invalid line in '$Path': expected KEY=VALUE format."
        }

        $key = $line.Substring(0, $eqIndex).Trim()
        $val = $line.Substring($eqIndex + 1).Trim()

        if ($val.Length -ge 2) {
            $first = $val[0]
            $last = $val[$val.Length - 1]
            if (($first -eq '"' -and $last -eq '"') -or ($first -eq "'" -and $last -eq "'")) {
                $val = $val.Substring(1, $val.Length - 2)
            }
        }

        $values[$key] = $val
    }

    return $values
}

if (-not (Get-Command kubectl -ErrorAction SilentlyContinue)) {
    throw "kubectl not found in PATH."
}

if (-not (Test-Path -LiteralPath $EnvFile -PathType Leaf)) {
    throw "Env file not found: '$EnvFile'. Copy .env.example to .env and fill in real values."
}

if (-not (Test-Path -LiteralPath $SingBoxConfigFile -PathType Leaf)) {
    throw "sing-box config file not found: '$SingBoxConfigFile'. Copy sing-box.config.example.json to sing-box.config.json and fill in real values."
}

$resolvedEnvPath = (Resolve-Path -LiteralPath $EnvFile).Path
$resolvedSingBoxPath = (Resolve-Path -LiteralPath $SingBoxConfigFile).Path

# Validate sing-box config JSON before sending it to the cluster.
try {
    $null = [System.IO.File]::ReadAllText($resolvedSingBoxPath, [System.Text.Encoding]::UTF8) | ConvertFrom-Json
}
catch {
    throw "Invalid JSON in '$SingBoxConfigFile': $($_.Exception.Message)"
}

$envMap = Read-DotEnvFile -Path $resolvedEnvPath
$requiredKeys = @(
    "POSTGRES_USER",
    "POSTGRES_PASSWORD",
    "POSTGRES_DB",
    "RUNNER_TOKEN_SIGNING_KEY"
)

foreach ($reqKey in $requiredKeys) {
    if (-not $envMap.Contains($reqKey) -or [string]::IsNullOrWhiteSpace($envMap[$reqKey])) {
        throw "Missing or empty required key '$reqKey' in '$EnvFile'."
    }
}

$tempEnvFile = [System.IO.Path]::GetTempFileName()
try {
    $utf8NoBom = [System.Text.UTF8Encoding]::new($false)
    $lines = New-Object System.Collections.Generic.List[string]
    foreach ($entry in $envMap.GetEnumerator()) {
        $lines.Add("$($entry.Key)=$($entry.Value)")
    }
    [System.IO.File]::WriteAllLines($tempEnvFile, $lines, $utf8NoBom)

    Write-Output "Applying secret '$ControlSecretName' in namespace '$ControlNamespace' ($($envMap.Count) keys)..."
    Invoke-KubectlApplySecret -CreateArgs @(
        $ControlSecretName,
        "-n", $ControlNamespace,
        "--from-env-file=$tempEnvFile"
    )
}
finally {
    if (Test-Path -LiteralPath $tempEnvFile) {
        Remove-Item -LiteralPath $tempEnvFile -Force -ErrorAction SilentlyContinue
    }
}

Write-Output "Applying secret '$SingBoxSecretName' in namespace '$ProxyNamespace' (key: config.json)..."
Invoke-KubectlApplySecret -CreateArgs @(
    $SingBoxSecretName,
    "-n", $ProxyNamespace,
    "--from-file=config.json=$resolvedSingBoxPath"
)

Write-Output "Done. Secrets are up to date."
