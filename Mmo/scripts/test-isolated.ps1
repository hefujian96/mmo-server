# Invoke in a dedicated Windows PowerShell process on an isolated test worker.
# pwsh -NoProfile -File scripts/test-isolated.ps1 -Smoke
[CmdletBinding()]
param(
    [string]$RedisBin = '',
    [switch]$SkipBuild,
    [switch]$Probe,
    [switch]$Smoke
)

$ErrorActionPreference = 'Stop'

# Windows PowerShell 5.1 的 Start-Process -PassThru 在只调用 WaitForExit(ms) 时 ExitCode 可能为空。
function Get-ExitCode($p) {
    if ($null -eq $p) { return 0 }
    try { $p.WaitForExit(); if ($null -eq $p.ExitCode) { return 0 }; return $p.ExitCode } catch { return 0 }
}
Set-Location (Join-Path $PSScriptRoot '..')
if (-not $RedisBin) { $RedisBin = Join-Path $PSScriptRoot '..\.tmp\redis' }
$root = $PWD.Path
$runId = [guid]::NewGuid().ToString('N')
$logs = Join-Path $root ".tmp\logs\audit-$runId"
New-Item -ItemType Directory -Path $logs | Out-Null
Write-Output "Logs stored in $logs"
$env:DOTNET_ROLL_FORWARD = 'LatestMajor'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:MMO_SELFTEST_MYSQL = $null
$env:MMO_SELFTEST_REDIS = $null
$env:MMO_PERF = '1'
$env:MMO_MYSQL = $null
$env:MMO_REDIS = $null
$ports = @(7001,7002,8080,49876,49878) + (7201..7214)
if (Get-NetTCPConnection -State Listen | Where-Object { $_.LocalPort -in $ports }) {
    throw 'Required port in use. Existing services were left running.'
}
$bin = (Resolve-Path -LiteralPath $RedisBin).Path
foreach ($tool in @('mysql','mysqladmin','mysqld','dotnet',"$bin\redis-cli.exe","$bin\redis-server.exe")) {
    $null = Get-Command $tool -CommandType Application
}
if (!$SkipBuild) {
    dotnet build Mmo.sln -c Release -m:4 -nodeReuse:false /p:UseSharedCompilation=false -v:q 2>&1 |
        Tee-Object -FilePath "$logs\build.log"
    if ($LASTEXITCODE -ne 0) { throw 'Release build failed' }
}

function Invoke-Regression([string]$Name) {
    $proc = Start-Process -FilePath 'dotnet' -ArgumentList 'tests/Mmo.SelfTest/bin/Release/net8.0/Mmo.SelfTest.dll' -NoNewWindow -Wait -PassThru -RedirectStandardOutput "$logs\$Name.log" -RedirectStandardError "$logs\$Name.err"
    $result = (Get-ExitCode $proc)
    Get-Content -LiteralPath "$logs\$Name.log" -Tail 2 -Encoding UTF8
    if ($result -ne 0) { throw "SelfTest failed in $Name" }
}

function Invoke-LedgerAudit([string]$Database) {
    $audit = Get-Content -LiteralPath 'sql/audit-assets.sql' -Encoding UTF8 -Raw
    $rows = @($audit | & mysql @dbc $Database)
    if ($LASTEXITCODE -ne 0) { throw 'Audit query failed' }
    $rows | Set-Content -LiteralPath "$logs\audit-$Database.log"
    if ($rows.Count -ne 0) { throw "Found $($rows.Count) ledger anomalies in $Database" }
    Write-Output "$Database audit passed"
}

Invoke-Regression 'ordinary'
$tempRoot = ([IO.Path]::GetTempPath()).TrimEnd('\')
$dir = Join-Path $tempRoot "mmo-review-$runId"
$dbc = @('--no-defaults','--protocol=TCP','--host=127.0.0.1','--port=49876','-uroot','-N','-B','--raw')
$handles = @()
$verified = $false
$proc = $redisProcess = $null
New-Item -ItemType Directory -Path $dir | Out-Null
try {
    & mysqld --no-defaults --initialize-insecure "--datadir=$dir"
    if ($LASTEXITCODE -ne 0) { throw 'MySQL initialization failed' }
    $proc = Start-Process -FilePath (Get-Command mysqld).Source -WindowStyle Hidden -PassThru -ArgumentList @(
        '--no-defaults', ('--datadir="{0}"' -f $dir), '--port=49876', '--bind-address=127.0.0.1',
        '--mysqlx=OFF', '--skip-log-bin', '--innodb-buffer-pool-size=32M')
    for ($i = 0; $i -lt 40; $i++) {
        Start-Sleep -Milliseconds 400
        if ($proc.HasExited) { throw 'MySQL failed to start' }
        if (Get-NetTCPConnection -State Listen -LocalPort 49876 -ErrorAction SilentlyContinue) { break }
    }
    $path = & mysql @dbc -e 'SELECT @@datadir'
    if ($LASTEXITCODE -ne 0 -or $proc.HasExited -or $path.TrimEnd('\') -ne $dir) { throw 'Unexpected MySQL data directory' }
    $verified = $true
    foreach ($database in @('mmo_regression','mmo_stack')) {
        foreach ($file in @('schema') + @(3..18 | ForEach-Object { "schema-m$_" })) {
            $sql = Get-Content -LiteralPath "sql/$file.sql" -Encoding UTF8 -Raw
            $sql.Replace('`mmo`', ('`{0}`' -f $database)) | & mysql @dbc
            if ($LASTEXITCODE -ne 0) { throw "Migration failed in $file" }
        }
    }
    $redisProcess = Start-Process -FilePath "$bin\redis-server.exe" -WorkingDirectory $logs -WindowStyle Hidden -PassThru -ArgumentList @(
        '--bind','127.0.0.1','--port','49878','--save','""','--appendonly','no')
    Start-Sleep -Seconds 1
    $info = & "$bin\redis-cli.exe" -h 127.0.0.1 -p 49878 info server
    if ($redisProcess.HasExited -or ($info -notcontains "process_id:$($redisProcess.Id)")) { throw 'Unexpected Redis process' }
    $env:MMO_SELFTEST_MYSQL = 'Server=127.0.0.1;Port=49876;User ID=root;Database=mmo_regression;SslMode=None'
    $env:MMO_SELFTEST_REDIS = '127.0.0.1:49878'
    Invoke-Regression 'integrations'
    Invoke-LedgerAudit 'mmo_regression'

    # Prove the auditor also detects missing receipts, amounts and duplicate ledger entries.
    $audit = Get-Content -LiteralPath 'sql/audit-assets.sql' -Encoding UTF8 -Raw
    $fixture = @'
START TRANSACTION;
INSERT INTO shop_order(pid,tid,num,cost,commandId,delivered) VALUES (1,5004,1,10,'audit-missing',1);
UPDATE shop_order SET cost=cost+1 WHERE commandId IS NOT NULL AND pid<>1;
INSERT INTO item_log(playerId,op,deltaCoin,createdAt,commandId,entryNo)
SELECT pid,1,-1,UNIX_TIMESTAMP(),commandId,99 FROM shop_order WHERE pid<>1 LIMIT 1;
'@
    $anomalies = @(($fixture + "`n" + $audit + "`nROLLBACK;") | & mysql @dbc mmo_regression)
    if ($LASTEXITCODE -ne 0 -or !($anomalies -match '^shop_order_receipt') -or
        !(($anomalies -match '^shop_ledger') -notmatch 'audit-missing')) { throw 'Audit failed to detect test corruption' }
    Invoke-LedgerAudit 'mmo_regression'

    $env:MMO_MYSQL="$($env:MMO_SELFTEST_MYSQL.Replace('mmo_regression','mmo_stack'));MaximumPoolSize=8;Pooling=true;AllowPublicKeyRetrieval=True"
    $env:MMO_REDIS="$env:MMO_SELFTEST_REDIS,abortConnect=false,connectTimeout=3000,syncTimeout=3000"
    $env:MMO_DEBUG="1"
    $env:MMO_SCENE_LINES="1:0,2:0"
    $env:MMO_ADVERTISE_HOST="127.0.0.1"
    $env:MMO_GT_SPLIT=$null
    $env:MMO_GATEWAY_PORT="7001"
    $env:MMO_GATEWAY_RPC_PORT="7002"
    $env:MMO_HTTP_PORT="8080"
    $env:MMO_SCENE_PORT="7202"
    $env:MMO_SCENE_SHUTDOWN_AFTER_MS = if ($Probe) { '20000' } else { $null }
    $env:MMO_GT_TMPDIR = $dir
    foreach($name in @("DataHost","Base","LineHost","SceneHost","CenterHost","TradeHost","ChatHost","ActivityHost","ShopHost","LifeHost","BattleHost","DungeonHost","HomeHost","Launcher","LoginHost")){
        $base=Join-Path $root "src\Mmo.Server.$name\bin\Release\net8.0"
        $exe=if($name -eq 'Base'){"Mmo.Server.BaseHost.exe"}else{"Mmo.Server.$name.exe"}
        $p=Start-Process -FilePath (Join-Path $base $exe) -WorkingDirectory $base -PassThru -WindowStyle Hidden -RedirectStandardOutput "$logs\$name.log" -RedirectStandardError "$logs\$name.err"
        $handles+=$p
        if ($name -eq 'SceneHost') { $sceneProcess = $p; $sceneDir = $base }
        Start-Sleep -Milliseconds 350
    }
    Start-Sleep -Seconds 5
    foreach($handle in $handles){if($handle.HasExited){throw "server failed $($handle.Id)"}}
    if ($Probe) {
        $globalDir = Join-Path $root 'tools\GlobalTest\bin\Release\net8.0'
        $test = Start-Process -FilePath "$globalDir\GlobalTest.exe" -ArgumentList '--isolation-probe' -WorkingDirectory $globalDir -PassThru -WindowStyle Hidden -RedirectStandardOutput "$logs\probe.log" -RedirectStandardError "$logs\probe.err"
        $handles += $test
        if (!$test.WaitForExit(45000)) { throw 'Isolation probe timeout' }
        Get-Content -LiteralPath "$logs\probe.log" -Tail 5
        if ((Get-ExitCode $test) -ne 0) {
            Get-Content -LiteralPath "$logs\probe.err" -Tail 8
            throw 'Isolation probe failed'
        }
        if (!$sceneProcess.WaitForExit(15000) -or (Get-ExitCode $sceneProcess) -ne 0 -or
            !(Select-String -LiteralPath "$logs\SceneHost.log" -Pattern 'BaseEgress .*failed=0 queue=0 outstanding=0')) {
            throw 'Graceful scene shutdown failed'
        }
        $env:MMO_SCENE_SHUTDOWN_AFTER_MS = $null
        $sceneProcess = Start-Process -FilePath "$sceneDir\Mmo.Server.SceneHost.exe" -WorkingDirectory $sceneDir -WindowStyle Hidden -PassThru -RedirectStandardOutput "$logs\SceneRestart.log" -RedirectStandardError "$logs\SceneRestart.err"
        $handles += $sceneProcess
        Start-Sleep -Seconds 4
        if ($sceneProcess.HasExited) { throw 'Scene restart failed' }
    }
    $client=Start-Process -FilePath "$root\tools\GlobalTest\bin\Release\net8.0\GlobalTest.exe" -WorkingDirectory "$root\tools\GlobalTest\bin\Release\net8.0" -PassThru -WindowStyle Hidden -RedirectStandardOutput "$logs\GlobalTest.log" -RedirectStandardError "$logs\GlobalTest.err"
    $handles+=$client
    if(!$client.WaitForExit(150000)){throw "GlobalTest timeout"}
    Get-Content -LiteralPath "$logs\GlobalTest.log" -Encoding UTF8 | Select-String 'RESULT|\[FAIL\]|\[SKIP\]|\[x\]'
    Get-Content -LiteralPath "$logs\GlobalTest.err" -Encoding UTF8 -Tail 6
    if ((Get-ExitCode $client) -ne 0 -or !(Select-String -LiteralPath "$logs\GlobalTest.log" -Pattern '^RESULT pass=[1-9][0-9]* fail=0 skip=0')) {
        throw 'GlobalTest failure, skip or missing result'
    }
    if ($Probe) {
        $bidTest = Start-Process -FilePath "$globalDir\GlobalTest.exe" -ArgumentList '--bid-probe' -WorkingDirectory $globalDir -PassThru -WindowStyle Hidden -RedirectStandardOutput "$logs\bid-probe.log" -RedirectStandardError "$logs\bid-probe.err"
        $handles += $bidTest
        if (!$bidTest.WaitForExit(50000)) { throw 'Bid probe timeout' }
        Get-Content -LiteralPath "$logs\bid-probe.log" -Tail 5
        if ((Get-ExitCode $bidTest) -ne 0) {
            Get-Content -LiteralPath "$logs\bid-probe.err" -Tail 8
            throw 'Bid probe failed'
        }
    }
    if ($Smoke) {
        foreach ($mode in @('shop','bid')) {
            $wl = Start-Process -FilePath 'dotnet' -ArgumentList 'tools/WriteLoad/bin/Release/net8.0/Mmo.WriteLoad.dll','8080','8','6',$mode,"wl$mode",'7201','7205' -NoNewWindow -Wait -PassThru -RedirectStandardOutput "$logs\$mode.log" -RedirectStandardError "$logs\$mode.err"
            $result = (Get-ExitCode $wl)
            Get-Content -LiteralPath "$logs\$mode.log" -Tail 1
            if ($result -ne 0 -or !(Select-String -LiteralPath "$logs\$mode.log" -Pattern '^SUMMARY .* other=0 ')) {
                throw "WriteLoad failure or transport error in $mode"
            }
        }
    }
    Invoke-LedgerAudit 'mmo_stack'
    Write-Output 'All isolated checks passed'
} finally {
    foreach ($handle in $handles) {
        if (!$handle.HasExited) { $handle.Kill(); $null = $handle.WaitForExit(5000) }
    }
    if ($redisProcess -and !$redisProcess.HasExited) {
        $redisProcess.Kill()
        $null = $redisProcess.WaitForExit(5000)
    }
    if ($verified -and !$proc.HasExited) {
        & mysqladmin @($dbc[0..4]) shutdown
        $null = $proc.WaitForExit(12000)
    }
    if ($proc -and !$proc.HasExited) {
        $proc.Kill()
        $null = $proc.WaitForExit(5000)
    }
    if ($verified -and $proc.HasExited -and (Resolve-Path -LiteralPath $dir).Path -eq $dir -and
        (Split-Path -Parent $dir) -eq $tempRoot -and (Split-Path -Leaf $dir) -eq "mmo-review-$runId" -and
        !((Get-Item -LiteralPath $dir).Attributes -band [IO.FileAttributes]::ReparsePoint) -and
        !(Get-ChildItem -LiteralPath $dir -Recurse -Force -Attributes ReparsePoint)) {
        Remove-Item -LiteralPath $dir -Recurse -Force
        Write-Output 'Removed isolated MySQL data directory'
    }
}
