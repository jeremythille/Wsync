# Kill all running Wsync instances
Write-Host "Killing all running Wsync instances..." -ForegroundColor Yellow
$killScript = Join-Path (Join-Path (Split-Path -Parent $PSScriptRoot) "program") "kill_all_wsync_instances.ps1"
if (Test-Path $killScript) {
    & $killScript
} else {
    # Alternative: kill via process
    Get-Process Wsync -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
}

$stopwatch = [System.Diagnostics.Stopwatch]::StartNew()
do {
    $remainingProcesses = @(Get-Process -Name "Wsync" -ErrorAction SilentlyContinue)
    if ($remainingProcesses.Count -eq 0) {
        break
    }
    Start-Sleep -Milliseconds 100
} while ($stopwatch.Elapsed.TotalSeconds -lt 5)

if ($remainingProcesses.Count -gt 0) {
    Write-Error "Could not stop all Wsync instances; aborting build."
    exit 1
}

# Build the application
Write-Host "`nBuilding Wsync..." -ForegroundColor Yellow
Push-Location (Split-Path -Parent $PSScriptRoot)
dotnet build source
Pop-Location

Write-Host "`nBuild complete!" -ForegroundColor Green
