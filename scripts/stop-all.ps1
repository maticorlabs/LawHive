$root = Split-Path -Parent $PSScriptRoot
$pidFile = Join-Path $root "logs/pids.txt"
if (-not (Test-Path $pidFile)) { Write-Host "No running services recorded."; return }

# `dotnet run` hosts each service in a child process; collect children with a single process query.
$ids = @(Get-Content $pidFile | ForEach-Object { [int]$_ })
$children = @(Get-CimInstance Win32_Process -Property ProcessId, ParentProcessId -ErrorAction SilentlyContinue |
    Where-Object { $ids -contains [int]$_.ParentProcessId } | ForEach-Object { [int]$_.ProcessId })

foreach ($id in $children + $ids) {
    try { Stop-Process -Id $id -Force -ErrorAction Stop; Write-Host "stopped $id" } catch { }
}
Remove-Item $pidFile
