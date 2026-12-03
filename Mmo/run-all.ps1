# Start all Mmo service processes (M5 distributed)
# Usage: .\run-all.ps1          start all and keep alive
#        .\run-all.ps1 -Stop    stop all
param(
    [switch]$Stop,
    [string]$Config = "Debug"
)

$ErrorActionPreference = 'Continue'
$Root = Split-Path -Parent $MyInvocation.MyCommand.Path

$Services = @(
    @{ Name = "Data";    Exe = "Mmo.Server.DataHost";   Proj = "Mmo.Server.DataHost";  Port = 7203 },
    @{ Name = "Base";    Exe = "Mmo.Server.BaseHost";   Proj = "Mmo.Server.Base";      Port = 7201 },
    @{ Name = "Scene";   Exe = "Mmo.Server.SceneHost";  Proj = "Mmo.Server.SceneHost"; Port = 7202 },
    @{ Name = "Center";  Exe = "Mmo.Server.CenterHost"; Proj = "Mmo.Server.CenterHost";Port = 7204 },
    @{ Name = "Trade";   Exe = "Mmo.Server.TradeHost";  Proj = "Mmo.Server.TradeHost"; Port = 7205 },
    @{ Name = "Chat";    Exe = "Mmo.Server.ChatHost";   Proj = "Mmo.Server.ChatHost";  Port = 7206 },
    @{ Name = "Gateway"; Exe = "Mmo.Server.Launcher";   Proj = "Mmo.Server.Launcher";  Port = 7001 },
    @{ Name = "Login";   Exe = "Mmo.Server.LoginHost";  Proj = "Mmo.Server.LoginHost"; Port = 8080 }
)

if ($Stop) {
    Get-Process "Mmo.Server.*" -ErrorAction SilentlyContinue | Stop-Process -Force
    Write-Host "all services stopped"
    return
}

Write-Host "================ starting distributed services ================"

foreach ($s in $Services) {
    $dir = Join-Path $Root ("src\" + $s.Proj + "\bin\" + $Config + "\net8.0")
    $exe = Join-Path $dir ($s.Exe + ".exe")

    if (-not (Test-Path $exe)) {
        Write-Host ("  [skip] {0,-8} not built yet" -f $s.Name)
        continue
    }

    $p = Start-Process -FilePath $exe -WorkingDirectory $dir -PassThru -WindowStyle Hidden
    Write-Host ("  [start] {0,-8} pid={1,-6} port={2}" -f $s.Name, $p.Id, $s.Port)
    Start-Sleep -Milliseconds 700
}

Start-Sleep -Seconds 3

Write-Host ""
Write-Host "port check:"
foreach ($pt in 7001, 7002, 7201, 7202, 7204, 7205, 7206, 8080) {
    try {
        $c = New-Object System.Net.Sockets.TcpClient
        $c.Connect('127.0.0.1', $pt)
        Write-Host ("  {0} listening" -f $pt)
        $c.Close()
    } catch {
        Write-Host ("  {0} DOWN" -f $pt)
    }
}

Write-Host ""
Write-Host "keeping processes alive (Ctrl+C or .\run-all.ps1 -Stop)"

while ($true) {
    Start-Sleep -Seconds 10
    $alive = (Get-Process "Mmo.Server.*" -ErrorAction SilentlyContinue | Measure-Object).Count
    if ($alive -eq 0) { Write-Host "all processes exited"; break }
}
