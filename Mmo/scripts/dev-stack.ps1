# Dev stack launcher with per-process log files (ASCII only on purpose).
#
# Why not run-all.ps1: that one starts processes with NO stdout redirect,
# which hangs in non-interactive sessions, and it cannot run a 2nd gateway.
#
# Usage:
#   .\dev-stack.ps1 -Tag p0 -Dual      start 8 services + gateway B (7011/7012)
#   .\dev-stack.ps1 -Tag p1            start 8 services only (gateway A 7001/7002)
#   .\dev-stack.ps1 -Stop              stop every Mmo.Server.* process
#
# Logs: <repo>\Mmo\.tmp\logs\<Tag>\<Tag>-<name>.log (+ .err.log)
# Must be run inside a background job, otherwise processes die with the shell.

param(
    [switch]$Stop,
    [switch]$Dual,
    [switch]$MultiScene,
    [string]$Tag = "run",
    [string]$Config = "Debug"
)

$ErrorActionPreference = 'Continue'
$Root = Split-Path -Parent $PSScriptRoot

# 机器上可能只装了更新版本的 .NET 运行时（例如只有 10.x/11.x）。
# 让 net8.0 编译出来的程序向上滚动，否则子进程会以
# "You must install .NET 8.0 runtime" 直接退出。
$env:DOTNET_ROLL_FORWARD = 'LatestMajor'

if ($Stop) {
    Get-Process "Mmo.Server.*" -ErrorAction SilentlyContinue | Stop-Process -Force
    Write-Host "[stack] all Mmo.Server.* stopped"
    return
}

$Services = @(
    @{ Name = "data";    Exe = "Mmo.Server.DataHost";   Proj = "Mmo.Server.DataHost";   Port = 7203 },
    @{ Name = "base";    Exe = "Mmo.Server.BaseHost";   Proj = "Mmo.Server.Base";       Port = 7201 },
    @{ Name = "line";    Exe = "Mmo.Server.LineHost";   Proj = "Mmo.Server.LineHost";   Port = 7207 },
    @{ Name = "scene";   Exe = "Mmo.Server.SceneHost";  Proj = "Mmo.Server.SceneHost";  Port = 7202 },
    @{ Name = "center";  Exe = "Mmo.Server.CenterHost"; Proj = "Mmo.Server.CenterHost"; Port = 7204 },
    @{ Name = "trade";   Exe = "Mmo.Server.TradeHost";  Proj = "Mmo.Server.TradeHost";  Port = 7205 },
    @{ Name = "chat";    Exe = "Mmo.Server.ChatHost";   Proj = "Mmo.Server.ChatHost";   Port = 7206 },
    @{ Name = "activity"; Exe = "Mmo.Server.ActivityHost"; Proj = "Mmo.Server.ActivityHost"; Port = 7209 },
    @{ Name = "shop";     Exe = "Mmo.Server.ShopHost";     Proj = "Mmo.Server.ShopHost";     Port = 7210 },
    @{ Name = "life";     Exe = "Mmo.Server.LifeHost";     Proj = "Mmo.Server.LifeHost";     Port = 7211 },
    @{ Name = "battle";   Exe = "Mmo.Server.BattleHost";   Proj = "Mmo.Server.BattleHost";   Port = 7212 },
    @{ Name = "dungeon";  Exe = "Mmo.Server.DungeonHost";  Proj = "Mmo.Server.DungeonHost";  Port = 7213 },
    @{ Name = "home";     Exe = "Mmo.Server.HomeHost";     Proj = "Mmo.Server.HomeHost";     Port = 7214 },
    @{ Name = "gateway-a"; Exe = "Mmo.Server.Launcher"; Proj = "Mmo.Server.Launcher";   Port = 7001 },
    @{ Name = "login";   Exe = "Mmo.Server.LoginHost";  Proj = "Mmo.Server.LoginHost";  Port = 8080 }
)

$LogDir = Join-Path $Root (".tmp\logs\" + $Tag)
New-Item -ItemType Directory -Force -Path $LogDir | Out-Null

function Start-One([string]$name, [string]$exe, [string]$dir, [hashtable]$envMap) {
    $out = Join-Path $LogDir ($Tag + "-" + $name + ".log")
    $errLog = Join-Path $LogDir ($Tag + "-" + $name + ".err.log")
    if (Test-Path $out) { Remove-Item $out -Force }
    if (Test-Path $errLog) { Remove-Item $errLog -Force }

    if ($envMap) {
        foreach ($k in $envMap.Keys) { Set-Item -Path ("Env:" + $k) -Value $envMap[$k] }
    }

    $p = Start-Process -FilePath $exe -WorkingDirectory $dir -PassThru -WindowStyle Hidden `
        -RedirectStandardOutput $out -RedirectStandardError $errLog

    if ($envMap) {
        foreach ($k in $envMap.Keys) { Remove-Item -Path ("Env:" + $k) -ErrorAction SilentlyContinue }
    }

    Write-Host ("[start] {0,-10} pid={1,-6} log={2}" -f $name, $p.Id, $out)
    return $p
}

Write-Host "================ dev stack [$Tag] ================"

foreach ($s in $Services) {
    $dir = Join-Path $Root ("src\" + $s.Proj + "\bin\" + $Config + "\net8.0")
    $exe = Join-Path $dir ($s.Exe + ".exe")

    if (-not (Test-Path $exe)) {
        Write-Host ("  [skip] {0,-10} not built: {1}" -f $s.Name, $exe)
        continue
    }

    if ($s.Name -eq "scene") {
        Start-One $s.Name $exe $dir @{ MMO_SCENE_LINES = "1:0,2:0"; MMO_SCENE_PORT = "7202" } | Out-Null
    } else {
        Start-One $s.Name $exe $dir $null | Out-Null
    }
    Start-Sleep -Milliseconds 600
}

if ($MultiScene) {
    $dir = Join-Path $Root ("src\Mmo.Server.SceneHost\bin\" + $Config + "\net8.0")
    $exe = Join-Path $dir "Mmo.Server.SceneHost.exe"
    if (Test-Path $exe) {
        # second line of map 1 on port 7208 -> players get split across two scene processes
        Start-One "scene-b" $exe $dir @{ MMO_SCENE_LINES = "1:1"; MMO_SCENE_PORT = "7208" } | Out-Null
        Start-Sleep -Milliseconds 600
    } else {
        Write-Host "  [skip] scene-b not built"
    }
}

if ($Dual) {
    $dir = Join-Path $Root ("src\Mmo.Server.Launcher\bin\" + $Config + "\net8.0")
    $exe = Join-Path $dir "Mmo.Server.Launcher.exe"
    if (Test-Path $exe) {
        # gateway B: game port 7011, internal push RPC 7012 (env override, same server.json)
        Start-One "gateway-b" $exe $dir @{ MMO_GATEWAY_PORT = "7011"; MMO_GATEWAY_RPC_PORT = "7012" } | Out-Null
        Start-Sleep -Milliseconds 600
    } else {
        Write-Host "  [skip] gateway-b not built"
    }
}

Start-Sleep -Seconds 4

$ports = @(7201, 7202, 7203, 7204, 7205, 7206, 7207, 7209, 7210, 7211, 7212, 7213, 7214, 7001, 7002, 8080)
if ($Dual) { $ports += 7011, 7012 }
if ($MultiScene) { $ports += 7208 }

Write-Host "port check:"
foreach ($pt in $ports) {
    $ok = $false
    try {
        $c = New-Object System.Net.Sockets.TcpClient
        $ok = $c.ConnectAsync('127.0.0.1', $pt).Wait(1500)
        try { $c.Close() } catch { }
    } catch { $ok = $false }
    Write-Host ("  {0} {1}" -f $pt, $(if ($ok) { "listening" } else { "DOWN" }))
}

Write-Host "[stack] alive, waiting (Ctrl+C / -Stop to end)"

while ($true) {
    Start-Sleep -Seconds 5
    $alive = (Get-Process "Mmo.Server.*" -ErrorAction SilentlyContinue | Measure-Object).Count
    if ($alive -eq 0) { Write-Host "[stack] all processes exited"; break }
}
