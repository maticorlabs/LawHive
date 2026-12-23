<#
.SYNOPSIS
  Builds the solution and starts all LawHive microservices in the background.
  UI + API gateway: http://localhost:5000   (logs in ./logs, stop with ./scripts/stop-all.ps1)
#>
param(
    [switch] $NoBuild,
    # Development enables the gateway's local dev login (users in src/Services/LawHive.Gateway/appsettings.Development.json).
    # Use Production once Authentication:Oidc is configured.
    [string] $Environment = "Development"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$logs = Join-Path $root "logs"
New-Item -ItemType Directory -Force $logs | Out-Null

$dotnet = (Get-Command dotnet -ErrorAction SilentlyContinue).Source
if (-not $dotnet) { $dotnet = Join-Path $env:USERPROFILE ".dotnet/dotnet.exe" }
if (-not (Test-Path $dotnet)) { throw "dotnet SDK not found. Install .NET 10 SDK." }

if (-not $NoBuild) {
    & $dotnet build (Join-Path $root "LawHive.slnx") -c Debug -v q
    if ($LASTEXITCODE -ne 0) { throw "Build failed" }
}

$services = @(
    @{ Name = "extraction"; Project = "LawHive.Extraction.Api"; Port = 5102 },
    @{ Name = "index";      Project = "LawHive.Index.Api";      Port = 5103 },
    @{ Name = "agents";     Project = "LawHive.Agents.Api";     Port = 5104 },
    @{ Name = "documents";  Project = "LawHive.Documents.Api";  Port = 5101 },
    @{ Name = "gateway";    Project = "LawHive.Gateway";        Port = 5000 }
)

# Shared secret for service-to-service tokens: generated once per installation, never committed (data/ is git-ignored).
$keyFile = Join-Path $root "data/service-auth.key"
if (-not $env:ServiceAuth__SigningKey) {
    if (-not (Test-Path $keyFile)) {
        New-Item -ItemType Directory -Force (Split-Path $keyFile) | Out-Null
        $bytes = New-Object byte[] 48
        [System.Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
        [Convert]::ToBase64String($bytes) | Set-Content -NoNewline -Encoding ascii $keyFile
        Write-Host "Generated service signing key in $keyFile"
    }
    $env:ServiceAuth__SigningKey = (Get-Content -Raw $keyFile).Trim()
}
$env:ASPNETCORE_ENVIRONMENT = $Environment
$env:DOTNET_ENVIRONMENT = $Environment

$pids = @()
foreach ($s in $services) {
    $dir = Join-Path $root "src/Services/$($s.Project)"
    $p = Start-Process -FilePath $dotnet -ArgumentList @("run", "--no-build", "--no-launch-profile") `
        -WorkingDirectory $dir -WindowStyle Hidden -PassThru `
        -RedirectStandardOutput (Join-Path $logs "$($s.Name).log") -RedirectStandardError (Join-Path $logs "$($s.Name).err.log")
    $pids += $p.Id
    Write-Host ("started {0,-11} pid {1,-6} http://localhost:{2}" -f $s.Name, $p.Id, $s.Port)
}
$pids | Set-Content (Join-Path $logs "pids.txt")

Write-Host "Waiting for health checks..."
foreach ($s in $services) {
    $ok = $false
    for ($i = 0; $i -lt 60 -and -not $ok; $i++) {
        try { Invoke-WebRequest "http://localhost:$($s.Port)/alive" -UseBasicParsing -TimeoutSec 2 | Out-Null; $ok = $true } catch { Start-Sleep -Milliseconds 500 }
    }
    Write-Host ("  {0,-11} {1}" -f $s.Name, $(if ($ok) { "up" } else { "NOT RESPONDING - see logs/$($s.Name).log" }))
}
Write-Host "Open http://localhost:5000"
