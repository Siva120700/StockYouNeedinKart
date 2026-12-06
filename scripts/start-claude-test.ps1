# Starts everything the Claude Test paper wallets need, unattended: Docker Desktop, the database container,
# then one Worker, the API and the web UI, each kept running by claude-test-keepalive.ps1.
# Run by the "StockYouNeed Claude Test" scheduled task at log-on and at 08:00; safe to run again at any time.
# Uses the already-built Debug binaries: after changing backend code, run `dotnet build` on the Worker and API.

$ErrorActionPreference = "Continue"
$root = Split-Path $PSScriptRoot -Parent
$logs = Join-Path $root "logs"
New-Item -ItemType Directory -Force $logs | Out-Null
function Write-Note([string]$Message) {
  "$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss') [start] $Message" |
    Out-File -Append -Encoding utf8 (Join-Path $logs "claude-test.log")
}

$dockerApp = "C:\Program Files\Docker\Docker\Docker Desktop.exe"
if (-not (Get-Process "Docker Desktop" -ErrorAction SilentlyContinue) -and (Test-Path $dockerApp)) {
  Start-Process $dockerApp
  Write-Note "started Docker Desktop"
}
for ($i = 0; $i -lt 120; $i++) {
  docker info *> $null
  if ($LASTEXITCODE -eq 0) { break }
  Start-Sleep -Seconds 5
}
docker start stockyouneed-db *> $null
for ($i = 0; $i -lt 60; $i++) {
  docker exec stockyouneed-db pg_isready -U postgres *> $null
  if ($LASTEXITCODE -eq 0) { break }
  Start-Sleep -Seconds 2
}
if ($LASTEXITCODE -ne 0) { Write-Note "database did not become ready; the keep-alive loops will retry" }
else { Write-Note "database ready" }

foreach ($t in "Worker", "Api", "Web", "Share", "Tunnel") {
  Start-Process powershell.exe -WindowStyle Hidden -ArgumentList @(
    "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", (Join-Path $PSScriptRoot "claude-test-keepalive.ps1"), "-Target", $t)
}
Write-Note "keep-alive loops launched (Worker, Api, Web, Share, Tunnel)"
