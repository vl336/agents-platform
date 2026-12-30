<#
.SYNOPSIS
    Idempotently creates or updates native Kubernetes Secrets for agents-platform
    from local files that are excluded from Git (.env, sing-box.config.json, and proxy.config.json).

.DESCRIPTION
    Compatible with Windows PowerShell 5.1 and PowerShell 7+.
    Never prints secret values to stdout.
    Uses server-side apply so secrets are not duplicated in last-applied-configuration.
#>
[CmdletBinding()]
param(
    [string]$EnvFile = ".env",
    [string]$SingBoxConfigFile = "sing-box.config.json",
    [string]$ProxyConfigFile = "proxy.config.json",
    [string]$ControlNamespace = "platform-control",
    [string]$ProxyNamespace = "proxy-system",
    [string]$ControlSecretName = "platform-control-secrets",
    [string]$ProxyConfigSecretName = "control-plane-proxy-config",
    [string]$SingBoxSecretName = "sing-box-config",
    [string]$KubeContext = ""
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

function Invoke-KubectlApplySecret {
    param(
        [string[]]$CreateArgs
    )

    $baseArgs = @()
    if (-not [string]::IsNullOrWhiteSpace($KubeContext)) {
        $baseArgs += @("--context", $KubeContext)
    }

    $previousOutputEncoding = $OutputEncoding
    try {
        $OutputEncoding = [System.Text.UTF8Encoding]::new($false)

        $manifest = & kubectl @baseArgs create secret generic @CreateArgs --dry-run=client -o yaml
        if ($LASTEXITCODE -ne 0) {
            throw "Failed to render secret manifest with kubectl create secret (exit code $LASTEXITCODE)."
        }

        $manifest | & kubectl @baseArgs apply --server-side --force-conflicts -f -
        if ($LASTEXITCODE -ne 0) {
            throw "Failed to apply secret manifest with kubectl apply (exit code $LASTEXITCODE)."
        }
    }
    finally {
        $OutputEncoding = $previousOutputEncoding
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
        if ($key -match '^export\s+(.+)$') {
            $key = $Matches[1].Trim()
        }

        $val = $line.Substring($eqIndex + 1).Trim()

        if ($val -match '^"([^"]*)"(?:\s+#.*)?$') {
            $val = $Matches[1]
        }
        elseif ($val -match "^'([^']*)'(?:\s+#.*)?$") {
            $val = $Matches[1]
        }
        elseif ($val -match '^(.*?)\s+#.*$') {
            $val = $Matches[1].TrimEnd()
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

if (-not (Test-Path -LiteralPath $ProxyConfigFile -PathType Leaf)) {
    throw "Proxy config file not found: '$ProxyConfigFile'. Copy proxy.config.example.json to proxy.config.json and fill in real values."
}

$resolvedEnvPath = (Resolve-Path -LiteralPath $EnvFile).Path
$resolvedSingBoxPath = (Resolve-Path -LiteralPath $SingBoxConfigFile).Path
$resolvedProxyConfigPath = (Resolve-Path -LiteralPath $ProxyConfigFile).Path

# Validate sing-box config JSON before sending it to the cluster.
try {
    $null = [System.IO.File]::ReadAllText($resolvedSingBoxPath, [System.Text.Encoding]::UTF8) | ConvertFrom-Json
}
catch {
    throw "Invalid JSON in '$SingBoxConfigFile': $($_.Exception.Message)"
}

# Validate proxy config JSON before sending it to the cluster.
try {
    $null = [System.IO.File]::ReadAllText($resolvedProxyConfigPath, [System.Text.Encoding]::UTF8) | ConvertFrom-Json
}
catch {
    throw "Invalid JSON in '$ProxyConfigFile': $($_.Exception.Message)"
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
    if ($envMap[$reqKey] -like "change-me*") {
        throw "Placeholder value detected for '$reqKey' in '$EnvFile'. Replace it with a real value."
    }
}

$signingKeyBytes = [System.Text.Encoding]::UTF8.GetByteCount($envMap["RUNNER_TOKEN_SIGNING_KEY"])
if ($signingKeyBytes -lt 32) {
    throw "'RUNNER_TOKEN_SIGNING_KEY' must be at least 32 bytes (got $signingKeyBytes)."
}

$tempEnvFile = [System.IO.Path]::GetTempFileName()
try {
    if ($PSVersionTable.PSEdition -eq "Core" -and ($IsLinux -or $IsMacOS)) {
        & chmod 600 $tempEnvFile | Out-Null
    }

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
        try {
            $length = (Get-Item -LiteralPath $tempEnvFile).Length
            if ($length -gt 0) {
                [System.IO.File]::WriteAllBytes($tempEnvFile, (New-Object byte[] $length))
            }
        }
        catch {
            # Best-effort wipe before delete
        }
        Remove-Item -LiteralPath $tempEnvFile -Force -ErrorAction SilentlyContinue
    }
}

Write-Output "Applying secret '$ProxyConfigSecretName' in namespace '$ControlNamespace' (key: proxy.json)..."
Invoke-KubectlApplySecret -CreateArgs @(
    $ProxyConfigSecretName,
    "-n", $ControlNamespace,
    "--from-file=proxy.json=$resolvedProxyConfigPath"
)

Write-Output "Applying secret '$SingBoxSecretName' in namespace '$ProxyNamespace' (key: config.json)..."
Invoke-KubectlApplySecret -CreateArgs @(
    $SingBoxSecretName,
    "-n", $ProxyNamespace,
    "--from-file=config.json=$resolvedSingBoxPath"
)

Write-Output "Done. Secrets are up to date."
