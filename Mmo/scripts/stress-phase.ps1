# 压测阶段执行器：起 Bot → 每 2 秒采样 CPU/内存 + 各服务 metrics 峰值 → 输出一张汇总。
# 用法: powershell -File scripts/stress-phase.ps1 -Count 400 -Seconds 75 -Ramp 40 -Prefix p1 -Tag p1-400 [-Chat 5] [-Mix 2]
param(
    [int]$Count = 200,
    [int]$Seconds = 75,
    [int]$Ramp = 40,
    [string]$Prefix = "s",
    [int]$Chat = 0,
    [int]$Mix = 0,
    [string]$Tag = "run",
    [string]$LogTag = "v1"
)

$ErrorActionPreference = "SilentlyContinue"

$root = Split-Path -Parent $PSScriptRoot
$dir = Join-Path $root ".tmp\stress\$Tag"
New-Item -ItemType Directory -Force -Path $dir | Out-Null
$csv = Join-Path $dir "phase.csv"

$env:DOTNET_ROLL_FORWARD = "LatestMajor"
$env:MMO_STRESS_COMBAT = "100"
if ($Chat -gt 0) { $env:MMO_STRESS_CHAT = "$Chat" } else { Remove-Item Env:MMO_STRESS_CHAT -ErrorAction SilentlyContinue }
if ($Mix -gt 0) { $env:MMO_STRESS_MIX = "$Mix" } else { Remove-Item Env:MMO_STRESS_MIX -ErrorAction SilentlyContinue }

$services = @("login", "gateway", "scene", "base", "data", "center", "trade", "chat",
              "activity", "shop", "life", "battle", "dungeon", "home", "line")
Set-Content -Path $csv -Value (("ts,totalCores,wsMB,botCores,botMB,sceneFrameAvgMs,sceneFrameMaxMs,sceneFps,gatewayFps,gatewayDrop,sceneDrop,dataPending,dataFailed") -split ',' -join ',') -Encoding UTF8

# ---- 起 Bot ----
$exe = Join-Path $root "tools\Stress\bin\Debug\net8.0\Mmo.Stress.exe"
$out = Join-Path $dir "bot.log"
$err = Join-Path $dir "bot.err.log"
$bot = Start-Process -FilePath $exe -ArgumentList @("8080", "$Count", "$Seconds", "$Ramp", "$Prefix") `
    -NoNewWindow -PassThru -RedirectStandardOutput $out -RedirectStandardError $err
try { $bot.ProcessorAffinity = [IntPtr]0x0F00 } catch { }

Start-Sleep -Seconds 3

$prev = @{}
$prevBot = $null
$peak = @{ cores = 0.0; ws = 0.0; botCores = 0.0; frameAvg = 0.0; frameMax = 0.0; fpsMin = 999.0;
           gwFpsMin = 999.0; gwDropMax = 0; sceneDropMax = 0; dataPendingMax = 0; dataFailedMax = 0 }

$logDir = Join-Path $root ".tmp\logs\$LogTag"

function Read-Tail([string]$path, [int]$lines = 40)
{
    if (-not (Test-Path $path)) { return @() }
    try { Get-Content $path -Tail $lines -Encoding UTF8 } catch { return @() }
}

$deadline = (Get-Date).AddSeconds($Seconds - 3)
while ((Get-Date) -lt $deadline -and -not $bot.HasExited)
{
    Start-Sleep -Seconds 2

    $procs = Get-Process | Where-Object { $_.ProcessName -like "*Mmo*" -and $_.ProcessName -notlike "*Stress*" }
    $cores = 0.0
    $ws = 0.0
    foreach ($p in $procs)
    {
        $key = "$($p.Id)"
        $ms = $p.TotalProcessorTime.TotalMilliseconds
        if (-not $prev.ContainsKey($key)) { $prev[$key] = $ms }
        $cores += [Math]::Max(0, $ms - $prev[$key]) / 2000.0
        $ws += $p.WorkingSet64 / 1MB
        $prev[$key] = $ms
    }

    $botCores = 0.0
    $botMb = 0.0
    $bp = Get-Process -Name "Mmo.Stress" -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($bp)
    {
        $bms = $bp.TotalProcessorTime.TotalMilliseconds
        if ($prevBot -eq $null) { $prevBot = $bms }
        $botCores = [Math]::Max(0, $bms - $prevBot) / 2000.0
        $prevBot = $bms
        $botMb = $bp.WorkingSet64 / 1MB
    }

    # ---- 场景 metrics ----
    $sceneLog = Join-Path $logDir "$LogTag-scene.log"
    $sceneLine = Read-Tail $sceneLog 60 | Where-Object { $_ -match '\[metrics\]' } | Select-Object -Last 1
    $frameAvg = 0.0; $frameMax = 0.0; $fps = 0.0; $sceneDrop = 0
    if ($sceneLine -and $sceneLine -match 'frame avg=([\d.]+)ms fps=([\d.]+) max=([\d.]+)ms') { $frameAvg = [double]$Matches[1]; $fps = [double]$Matches[2]; $frameMax = [double]$Matches[3] }
    if ($sceneLine -and $sceneLine -match 'drop=(\d+)') { $sceneDrop = [int]$Matches[1] }

    # ---- 网关 metrics（跑在 Launcher 进程）----
    $gwLog = Join-Path $logDir "$LogTag-gateway-a.log"
    $gwLine = Read-Tail $gwLog 80 | Where-Object { $_ -match '\[metrics\]' } | Select-Object -Last 1
    $gwFps = 0.0; $gwDrop = 0
    if ($gwLine -and $gwLine -match 'fps=([\d.]+)') { $gwFps = [double]$Matches[1] }
    if ($gwLine -and $gwLine -match 'drop=(\d+)') { $gwDrop = [int]$Matches[1] }

    # ---- Data metrics ----
    $dataLog = Join-Path $logDir "$LogTag-data.log"
    $dataLine = Read-Tail $dataLog 40 | Select-Object -Last 1
    $dataPending = 0; $dataFailed = 0
    if ($dataLine -and $dataLine -match 'pending=(\d+)') { $dataPending = [int]$Matches[1] }
    if ($dataLine -and $dataLine -match 'failed=(\d+)') { $dataFailed = [int]$Matches[1] }

    $row = @((Get-Date).ToString("HH:mm:ss"),
             [Math]::Round($cores, 2), [Math]::Round($ws, 1),
             [Math]::Round($botCores, 2), [Math]::Round($botMb, 1),
             $frameAvg, $frameMax, $fps, $gwFps, $gwDrop, $sceneDrop, $dataPending, $dataFailed)
    Add-Content -Path $csv -Value ($row -join ",") -Encoding UTF8

    $peak.cores = [Math]::Max($peak.cores, $cores)
    $peak.ws = [Math]::Max($peak.ws, $ws)
    $peak.botCores = [Math]::Max($peak.botCores, $botCores)
    $peak.frameAvg = [Math]::Max($peak.frameAvg, $frameAvg)
    $peak.frameMax = [Math]::Max($peak.frameMax, $frameMax)
    if ($fps -gt 0) { $peak.fpsMin = [Math]::Min($peak.fpsMin, $fps) }
    if ($gwFps -gt 0) { $peak.gwFpsMin = [Math]::Min($peak.gwFpsMin, $gwFps) }
    $peak.gwDropMax = [Math]::Max($peak.gwDropMax, $gwDrop)
    $peak.sceneDropMax = [Math]::Max($peak.sceneDropMax, $sceneDrop)
    $peak.dataPendingMax = [Math]::Max($peak.dataPendingMax, $dataPending)
    $peak.dataFailedMax = [Math]::Max($peak.dataFailedMax, $dataFailed)
}

try { $bot.WaitForExit(60000) | Out-Null } catch { }

Write-Host ("PHASE tag={0} bots={1} serverCoresPeak={2} serverWsPeak={3}MB botCoresPeak={4} sceneFrameAvgPeak={5}ms sceneFrameMax={6}ms sceneFpsMin={7} gatewayFpsMin={8} gatewayDrop={9} sceneDrop={10} dataPendingMax={11} dataFailedMax={12}" -f `
    $Tag, $Count, [Math]::Round($peak.cores, 2), [Math]::Round($peak.ws, 1), [Math]::Round($peak.botCores, 2),
    $peak.frameAvg, $peak.frameMax, $peak.fpsMin, $peak.gwFpsMin, $peak.gwDropMax, $peak.sceneDropMax, $peak.dataPendingMax, $peak.dataFailedMax)

Get-Content $out -Encoding UTF8 | Select-String -Pattern "SUMMARY" | ForEach-Object { $_.Line }
