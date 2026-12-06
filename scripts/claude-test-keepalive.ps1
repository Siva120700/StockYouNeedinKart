# Keeps one part of the Claude Test setup running: restarts it within a minute if it stops.
# A named mutex makes a second copy for the same target exit at once.
param(
  [Parameter(Mandatory = $true)][ValidateSet("Worker", "Api", "Web", "Share", "Tunnel")][string]$Target
)

$ErrorActionPreference = "Continue"
$root = Split-Path $PSScriptRoot -Parent
$logs = Join-Path $root "logs"
New-Item -ItemType Directory -Force $logs | Out-Null
$env:DOTNET_ENVIRONMENT = "Development"
$env:ASPNETCORE_ENVIRONMENT = "Development"
$dotnet = Join-Path $env:LOCALAPPDATA "Microsoft\dotnet\dotnet.exe"
if (-not (Test-Path $dotnet)) { $dotnet = "dotnet" }

$mutex = New-Object System.Threading.Mutex($false, "Global\StockYouNeed_ClaudeTest_$Target")
if (-not $mutex.WaitOne(0)) { exit 0 }

function Write-Note([string]$Message) {
  "$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss') [$Target] $Message" |
    Out-File -Append -Encoding utf8 (Join-Path $logs "claude-test.log")
}

function Test-Running {
  switch ($Target) {
    "Worker" { return [bool](Get-Process "StockYouNeed.Worker" -ErrorAction SilentlyContinue) }
    "Api"    { return [bool](Get-Process "StockYouNeed.Api" -ErrorAction SilentlyContinue) }
    "Web"    { return [bool](Get-NetTCPConnection -LocalPort 5173 -State Listen -ErrorAction SilentlyContinue) }
    "Share"  { return [bool](Get-NetTCPConnection -LocalPort 5090 -State Listen -ErrorAction SilentlyContinue) }
    "Tunnel" { return [bool](Get-Process "cloudflared" -ErrorAction SilentlyContinue) }
  }
}

while ($true) {
  if (Test-Running) { Start-Sleep -Seconds 60; continue }
  $out = Join-Path $logs ("{0}-{1}.log" -f $Target.ToLower(), (Get-Date -Format "yyyy-MM-dd"))
  Write-Note "starting; output in $out"
  switch ($Target) {
    "Worker" {
      Push-Location (Join-Path $root "backend\src\StockYouNeed.Worker")
      & $dotnet run --no-build 2>&1 | ForEach-Object { "$_" } | Out-File -Append -Encoding utf8 $out
      Pop-Location
    }
    "Api" {
      Push-Location (Join-Path $root "backend\src\StockYouNeed.Api")
      & $dotnet run --no-build --urls http://localhost:5080 2>&1 | ForEach-Object { "$_" } | Out-File -Append -Encoding utf8 $out
      Pop-Location
    }
    "Share" {
      # Friends' gateway: share build of the frontend behind one login (share/server.mjs).
      if (-not (Test-Path (Join-Path $root "share\share.local.json"))) { Write-Note "no share login set; not starting"; Start-Sleep -Seconds 600; continue }
      & node.exe (Join-Path $root "share\server.mjs") 2>&1 | ForEach-Object { "$_" } | Out-File -Append -Encoding utf8 $out
    }
    "Tunnel" {
      # Cloudflare quick tunnel to the gateway. Its address changes on every start; the current one is written to
      # logs\share-url.txt and claude-test.log.
      $cf = "${env:ProgramFiles(x86)}\cloudflared\cloudflared.exe"
      if (-not (Test-Path $cf)) { $cf = "cloudflared" }
      & $cf tunnel --no-autoupdate --url http://127.0.0.1:5090 2>&1 | ForEach-Object {
        $line = "$_"
        if ($line -match "https://[a-z0-9-]+\.trycloudflare\.com") {
          $Matches[0] | Out-File -Encoding utf8 (Join-Path $logs "share-url.txt")
          Write-Note "public link: $($Matches[0])"
        }
        $line
      } | Out-File -Append -Encoding utf8 $out
    }
    "Web" {
      Push-Location (Join-Path $root "frontend")
      & npx.cmd vite 2>&1 | ForEach-Object { "$_" } | Out-File -Append -Encoding utf8 $out
      Pop-Location
    }
  }
  Write-Note "stopped (exit $LASTEXITCODE); restarting in 30 seconds"
  Start-Sleep -Seconds 30
}
