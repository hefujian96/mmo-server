# 压测期间按固定间隔采样所有 Mmo 进程的 CPU / 内存，输出 CSV。
# 用法: pwsh -File scripts/stress-sample.ps1 -Tag p1 -Seconds 90 -IntervalSec 2
param(
    [string]$Tag = "run",
    [int]$Seconds = 60,
    [int]$IntervalSec = 2
)

$ErrorActionPreference = "SilentlyContinue"

$dir = Join-Path $PSScriptRoot "..\.tmp\stress\$Tag"
New-Item -ItemType Directory -Force -Path $dir | Out-Null
$csv = Join-Path $dir "samples.csv"

$services = @("login", "gateway", "scene", "base", "data", "center", "trade", "chat",
              "activity", "shop", "life", "battle", "dungeon", "home", "line")

$procs = Get-Process | Where-Object { $_.ProcessName -like "*Mmo*" -and $_.ProcessName -notlike "*Stress*" -and $_.ProcessName -notlike "*WriteLoad*" }
$map = @{}
foreach ($p in $procs)
{
    # 注意：dev-stack 里网关跑在 Mmo.Server.Launcher 进程里（gateway-a）
    $name = ($p.ProcessName -replace "Mmo\.Server\.", "" -replace "Host$", "").ToLowerInvariant()
    if ($name -eq "launcher") { $name = "gateway" }
    $map[$name] = $p
}

$header = @("ts", "totalCores", "wsMB", "botCores", "botMB")
foreach ($s in $services) { $header += "$($s)Cores"; $header += "$($s)MB" }
Set-Content -Path $csv -Value ($header -join ",") -Encoding UTF8

$prev = @{}
foreach ($k in $map.Keys) { $prev[$k] = $map[$k].TotalProcessorTime.TotalMilliseconds }

$start = Get-Date
$deadline = $start.AddSeconds($Seconds)

while ((Get-Date) -lt $deadline)
{
    Start-Sleep -Seconds $IntervalSec

    $row = @((Get-Date).ToString("HH:mm:ss"))
    $totalCores = 0.0
    $totalWs = 0.0
    $perSvc = @{}

    foreach ($k in $map.Keys)
    {
        $p = $map[$k]
        $cpuMs = $p.TotalProcessorTime.TotalMilliseconds
        $delta = [Math]::Max(0, $cpuMs - $prev[$k])
        $prev[$k] = $cpuMs

        $cores = $delta / ($IntervalSec * 1000.0)
        $ws = $p.WorkingSet64 / 1MB

        $perSvc[$k] = @($cores, $ws)
        $totalCores += $cores
        $totalWs += $ws
    }

    $row += [Math]::Round($totalCores, 2)
    $row += [Math]::Round($totalWs, 1)

    # 压测机（Bot 进程）自身开销：按需查找，进程还没起来就记 0
    $bot = Get-Process -Name "Mmo.Stress" -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($bot) {
        $botMs = $bot.TotalProcessorTime.TotalMilliseconds
        if (-not $prev.ContainsKey("__bot")) { $prev["__bot"] = $botMs }
        $row += [Math]::Round([Math]::Max(0, $botMs - $prev["__bot"]) / ($IntervalSec * 1000.0), 2)
        $row += [Math]::Round($bot.WorkingSet64 / 1MB, 1)
        $prev["__bot"] = $botMs
    } else { $row += 0; $row += 0 }

    foreach ($s in $services)
    {
        if ($perSvc.ContainsKey($s)) { $row += [Math]::Round($perSvc[$s][0], 2); $row += [Math]::Round($perSvc[$s][1], 1) }
        else { $row += 0; $row += 0 }
    }

    Add-Content -Path $csv -Value ($row -join ",") -Encoding UTF8
}

Write-Host "[sample] 完成，$csv"
