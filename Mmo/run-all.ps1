# 启动分布式服务（M5）
# 用法： .\run-all.ps1            启动全部
#        .\run-all.ps1 -Only base  只启动某个
param(
    [string]$Only = "",
    [string]$Config = "Debug"
)

$ErrorActionPreference = 'Stop'
$Root = Split-Path -Parent $MyInvocation.MyCommand.Path
$Procs = @()

function Start-Svc([string]$name, [string]$proj, [int]$port, [string[]]$argsList) {
    $dir = Join-Path $Root "src\$proj\bin\$Config\net8.0"
    if (-not (Test-Path $dir)) {
        Write-Host "  [跳过] $name —— 先编译：dotnet build $proj" -ForegroundColor Yellow
        return $null
    }

    $exe = Join-Path $dir "$name.exe"
    if (-not (Test-Path $exe)) { Write-Host "  [跳过] $name 找不到 $exe" -ForegroundColor Yellow; return $null }

    $p = Start-Process -FilePath $exe -ArgumentList $argsList -WorkingDirectory $dir -PassThru -WindowStyle Hidden
    Write-Host ("  [启动] {0,-10} pid={1,-6} port={2}" -f $name, $p.Id, $port)
    return $p
}

Write-Host "================ 启动分布式服务 ================" -ForegroundColor Cyan

if ($Only -eq "" -or $Only -eq "base") {
    $p = Start-Svc "Mmo.Server.BaseHost" "Mmo.Server.Base" 7201 @()
    if ($p) { $Procs += $p }
}

Start-Sleep -Milliseconds 800

if ($Only -eq "" -or $Only -eq "launcher") {
    # Launcher 目前承载：Gateway(7001) + Login(8080) + Scene
    $p = Start-Svc "Mmo.Server.Launcher" "Mmo.Server.Launcher" 7001 @()
    if ($p) { $Procs += $p }
}

Start-Sleep -Seconds 3

Write-Host ""
Write-Host "端口检查：" -ForegroundColor Cyan
foreach ($pt in 8080, 7001, 7201) {
    try {
        $c = New-Object System.Net.Sockets.TcpClient
        $c.Connect('127.0.0.1', $pt)
        Write-Host "  $pt 已监听" -ForegroundColor Green
        $c.Close()
    } catch { Write-Host "  $pt 未监听" -ForegroundColor Red }
}

Write-Host ""
Write-Host "停止： Get-Process Mmo.Server.* | Stop-Process -Force" -ForegroundColor DarkGray
