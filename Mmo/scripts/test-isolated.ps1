# Invoke in a dedicated Windows PowerShell process on an isolated test worker.
# pwsh -NoProfile -File scripts/test-isolated.ps1 -Smoke
[CmdletBinding()]
param(
    [string]$RedisBin = '',
    [switch]$SkipBuild,
    [switch]$SkipRank,
    [switch]$Probe,
    [switch]$RestartTrade,
    [switch]$Recovery,
    [switch]$Dual,
    [ValidateRange(0,86400)][int]$SoakSeconds = 0,
    [ValidateRange(1,10000)][int]$SoakBots = 16,
    [ValidateRange(1,1000)][int]$SoakRamp = 8,
    [switch]$DatabaseProfile,
    [switch]$DataCapacity,
    [switch]$BaseDataCapacity,
    [ValidateSet(0,1500,2000,2250,2500)][int]$BaseDataRate = 0,
    [ValidateSet(20,40,60,120,300)][int]$BaseDataSeconds = 60,
    [ValidateRange(2,64)][int]$DataPoolSize = 8,
    [switch]$CapacityOnly,
    [string]$OnlineSteps = '',
    [switch]$SingleScene,
    [long]$OnlineBotMask = 0,
    [long]$OnlineSceneMask = 0,
    [long]$OnlineGatewayMask = 0,
    [ValidateRange(1,200)][int]$OnlineRamp = 40,
    [ValidateRange(15,1800)][int]$OnlineHoldSeconds = 60,
    [switch]$OnlineProbe,
    [switch]$OnlineDownlinkProfile,
    [ValidateRange(64,65536)][ValidateScript({$_ % 64 -eq 0})][int]$CapacitySamples = 512,
    [ValidateRange(1,32)][int]$CapacityBatchSize = 8,
    [switch]$Smoke
)

$ErrorActionPreference = 'Stop'

# Windows PowerShell 5.1 的 Start-Process -PassThru 在只调用 WaitForExit(ms) 时 ExitCode 可能为空。
function Test-RegressionResult($Process, [string]$OutputLog, [string]$SuccessMarker) {
    if (!$Process -or !$Process.HasExited) { return $false }
    $Process.WaitForExit()
    if ($null -ne $Process.ExitCode -and $Process.ExitCode -ne 0) { return $false }
    # Windows PowerShell may lose ExitCode. A positive completion marker is mandatory on both runtimes.
    return [bool](Select-String -LiteralPath $OutputLog -Encoding UTF8 -Pattern $SuccessMarker -Quiet)
}
if ($SoakSeconds -gt 0 -and $SoakSeconds -lt 12 + [Math]::Ceiling($SoakBots / $SoakRamp)) {
    throw 'SoakSeconds must include the ramp and at least 12 seconds for login and sampling.'
}
if ($OnlineBotMask -or $OnlineSceneMask -or $OnlineGatewayMask) {
    if (!$OnlineSteps) { throw 'Online CPU masks require OnlineSteps' }
    $allowed = [Diagnostics.Process]::GetCurrentProcess().ProcessorAffinity.ToInt64()
    $used = 0L
    foreach ($mask in @($OnlineBotMask,$OnlineSceneMask,$OnlineGatewayMask)) {
        if ($mask -lt 0 -or ($mask -band $allowed) -ne $mask -or ($mask -band $used)) {
            throw 'Use non-overlapping CPU masks inside the current processor affinity'
        }
        $used = $used -bor $mask
    }
}
if ($SingleScene -and !$OnlineSteps) { throw 'SingleScene requires OnlineSteps' }
if ($OnlineDownlinkProfile -and !$OnlineSteps) { throw 'OnlineDownlinkProfile requires OnlineSteps' }
if ($BaseDataRate -and !$BaseDataCapacity) { throw 'BaseDataRate requires BaseDataCapacity' }
if ($BaseDataCapacity -and ($OnlineSteps -or $CapacityOnly -or $Probe -or $RestartTrade -or $Recovery -or $Dual -or $Smoke -or $SoakSeconds)) {
    throw 'Base/Data capacity runs only Base and DataHost.'
}
if ($OnlineSteps) {
    if ($OnlineSteps -notmatch '^[1-9][0-9]{0,3}(,[1-9][0-9]{0,3}){0,11}$' -or
        $CapacityOnly -or $Probe -or $RestartTrade -or $Recovery -or $Dual -or $Smoke -or $SoakSeconds) {
        throw 'Use a comma-separated list of online targets without other full-stack tests.'
    }
    $targets = [int[]]($OnlineSteps.Split(','))
    if ($targets[-1] -gt 6000 -or (($targets | Sort-Object -Unique) -join ',') -ne $OnlineSteps) {
        throw 'Online steps must increase and stay within the isolated limit of 6000 players.'
    }
}
if ($CapacityOnly -and ($Probe -or $RestartTrade -or $Recovery -or $Dual -or $Smoke -or $SoakSeconds)) {
    throw 'CapacityOnly cannot be combined with full-stack tests.'
}
if ($RestartTrade) { $Probe = $true }
$env:MMO_GT_TRADE_RESTART = $null
Set-Location (Join-Path $PSScriptRoot '..')
if (-not $RedisBin) { $RedisBin = Join-Path $PSScriptRoot '..\.tmp\redis' }
$root = $PWD.Path
$runId = [guid]::NewGuid().ToString('N')
$logs = Join-Path $root ".tmp\logs\audit-$runId"
New-Item -ItemType Directory -Path $logs | Out-Null
# 整轮使用同一份迁移和核对脚本，避免长测过程中工作区的 SQL 更新改变验收条件。
$sqlSnapshot = Join-Path $logs 'sql'
New-Item -ItemType Directory -Path $sqlSnapshot | Out-Null
Copy-Item -Path 'sql/*.sql' -Destination $sqlSnapshot
$env:MMO_GT_SQL = $sqlSnapshot
Write-Output "Logs stored in $logs"
if ($OnlineDownlinkProfile) {
    # 同机整栈对照用。仅影响本次隔离进程及其子进程，不改机器配置和正式服务默认值。
    $OnlineProbe = $true
    $SkipRank = $true
    $profileSettings = [ordered]@{
        DOTNET_GCConserveMemory = '5'
        DOTNET_GCHeapCount = '4'
        DOTNET_SYSTEM_NET_SOCKETS_INLINE_COMPLETIONS = '0'
        MMO_DATA_POOL_MODE = 'quota'
        MMO_DATA_POSITION_SLOTS = '2'
        MMO_BASE_PLAYER_LIST_LANES = '4'
        MMO_GATEWAY_MIN_WORKERS = '24'
        MMO_GATEWAY_SEND_WORKERS = '0'
        MMO_GATEWAY_PUSH_LANES = '4'
        MMO_PUSH_NODELAY = '1'
        MMO_SCENE_PUSH_CONNECTIONS = '4'
        MMO_SCENE_PUSH_WINDOW = '2'
        MMO_SCENE_PUSH_DRAIN = '1'
        MMO_SCENE_PUSH_MERGE = '1'
        MMO_SCENE_PUSH_AGE_MS = '0'
        MMO_SCENE_STAGGER = '1'
    }
    foreach ($entry in $profileSettings.GetEnumerator()) {
        [Environment]::SetEnvironmentVariable($entry.Key, $entry.Value, 'Process')
    }
    $profileSettings | ConvertTo-Json | Set-Content -LiteralPath "$logs/online-profile.json" -Encoding utf8
    Write-Output 'ONLINE_PROFILE local downlink, same-host probe enabled, settings recorded in online-profile.json'
}
$env:DOTNET_ROLL_FORWARD = 'LatestMajor'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:MMO_SELFTEST_MYSQL = $null
$env:MMO_SELFTEST_REDIS = $null
$env:MMO_PERF = '1'
$env:MMO_TEST_SKIP_RANK = if ($SkipRank) { '1' } else { $null }
if ($SkipRank) { Write-Output 'TEST_SCOPE rank=disabled (local, cross-server, arena, mixed workload)' }

function Test-IsolatedWorkloadScope {
    if (!$SkipRank) { return }
    if (!(Select-String -LiteralPath "$logs/Base.log" -Quiet -Pattern 'rankEnabled=False')) {
        throw 'Base did not confirm disabled ranking. Rebuild before running with -SkipRank.'
    }
    foreach ($file in @('Launcher.log','GatewayB.log','CenterHost.log','online.log','GlobalTest.log')) {
        $log = Join-Path $logs $file
        if ((Test-Path -LiteralPath $log) -and
            (Select-String -LiteralPath $log -Quiet -Pattern '/Rank(Top|MyRank) n=[1-9]|"rank":\{|【排行】')) {
            throw "Unexpected ranking activity in $file"
        }
    }
    Write-Output 'TEST_SCOPE ranking disabled in Base and no rank requests observed'
}
$env:MMO_MYSQL = $null
$env:MMO_REDIS = $null
$ports = @(14876,14878)
if ($BaseDataCapacity) { $ports += 7201,7203 }
elseif (!$CapacityOnly) { $ports += @(7001,7002,8080) + (7201..7214) }
if ($Dual) { $ports += 7011,7012,7301 }
# A TCP port can be reserved by Windows or used by an outbound connection
# without a listener. Check bindability before the build or any fault injection.
foreach ($port in $ports) {
    $ip = if ($port -in 14876,14878) { [Net.IPAddress]::Loopback } else { [Net.IPAddress]::Any }
    $socket = [Net.Sockets.Socket]::new([Net.Sockets.AddressFamily]::InterNetwork,
        [Net.Sockets.SocketType]::Stream, [Net.Sockets.ProtocolType]::Tcp)
    try {
        $socket.ExclusiveAddressUse = $true
        $socket.Bind([Net.IPEndPoint]::new($ip, $port))
    } catch {
        throw "Required TCP port $port is unavailable. Existing services were left running. $($_.Exception.Message)"
    } finally {
        $socket.Dispose()
    }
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
    $proc = Start-Process -FilePath 'dotnet' -ArgumentList 'tests/Mmo.SelfTest/bin/Release/net8.0/Mmo.SelfTest.dll' -WindowStyle Hidden -Wait -PassThru -RedirectStandardOutput "$logs\$Name.log" -RedirectStandardError "$logs\$Name.err"
    $ok = Test-RegressionResult $proc "$logs\$Name.log" '^SELFTEST pass=[1-9][0-9]* fail=0$'
    Get-Content -LiteralPath "$logs\$Name.log" -Tail 2 -Encoding UTF8
    if (!$ok) { throw "SelfTest failed in $Name" }
}

function Invoke-LedgerAudit([string]$Database) {
    $audit = Get-Content -LiteralPath "$sqlSnapshot/audit-assets.sql" -Encoding UTF8 -Raw
    $rows = @($audit | & mysql @dbc $Database)
    if ($LASTEXITCODE -ne 0) { throw 'Audit query failed' }
    $rows | Set-Content -LiteralPath "$logs\audit-$Database.log"
    if ($rows.Count -ne 0) { throw "Found $($rows.Count) ledger anomalies in $Database" }
    Write-Output "$Database audit passed"
}

function Invoke-DataCapacity {
    $rows = foreach ($mode in @('batch','asset','mixed')) {
        foreach ($count in 1,4,16,32) {
            $name = "capacity-$mode-$count"
            $out = "$logs\$name.log"
            $err = "$logs\$name.err"
            $arguments = @('tests/Mmo.SelfTest/bin/Release/net8.0/Mmo.SelfTest.dll',
                '--data-capacity', $mode, $count, $CapacitySamples, $CapacityBatchSize)
            $driver = Start-Process -FilePath 'dotnet' -ArgumentList $arguments -WindowStyle Hidden -PassThru -RedirectStandardOutput $out -RedirectStandardError $err
            if (!$driver.WaitForExit(120000 + 100 * $CapacitySamples)) {
                $driver.Kill($true)
                $null = $driver.WaitForExit(5000)
                throw "Data capacity timeout in $name"
            }
            $driver.WaitForExit()
            $line = Select-String -LiteralPath $out -Pattern '^CAPACITY ' | Select-Object -Last 1
            if (!$line) {
                Get-Content $err -Tail 12 | Out-Host
                throw "Missing capacity result in $name"
            }
            $json = $line.Line.Substring(9)
            $json | Add-Content -LiteralPath "$logs\capacity.jsonl" -Encoding UTF8
            $report = $json | ConvertFrom-Json
            if ($driver.ExitCode -ne 0 -or !$report.complete -or !$report.verified -or
                $report.mode -ne $mode -or $report.workers -ne $count -or
                $report.batch.success + $report.asset.success -ne $CapacitySamples) {
                Get-Content $err -Tail 12 | Out-Host
                throw "Failed Data capacity checks in $name"
            }
            foreach ($path in 'batch','asset') {
                $r = $report.$path
                if (!$r.sent) { continue }
                $s = $report.server.$path
                [pscustomobject]@{
                    Mode = $mode
                    Workers = $count
                    Path = $path
                    Width = $report.width
                    Success = $r.success
                    RpcPerSec = [Math]::Round($r.successPerSec, 1)
                    UpdatesPerSec = [Math]::Round($r.rowsPerSec, 1)
                    P99Ms = [Math]::Round($r.p99Ms, 3)
                    QueueP99Us = $s.Queue.p99Us
                    OpenP99Us = $s.Open.p99Us
                    ApplyP99Us = $s.Apply.p99Us
                    CommitP99Us = $s.Commit.p99Us
                    RowWaits = $report.rowWaits
                    RowWaitMs = $report.rowWaitMs
                    DataCpuCores = [Math]::Round($report.server.cpuCores, 2)
                    Gen2 = $report.server.gc[2]
                    Rejected = $r.rejected
                    Timeout = $r.timeout
                    Failed = $r.failed
                }
            }
            Write-Host "CAPACITY mode=$mode workers=$count verified=true samples=$CapacitySamples"
        }
    }
    $rows | Export-Csv -LiteralPath "$logs\capacity.csv" -Encoding UTF8
    $rows | Format-Table Mode,Workers,Path,Success,RpcPerSec,UpdatesPerSec,P99Ms,QueueP99Us,CommitP99Us,RowWaits | Out-Host
}

Invoke-Regression 'ordinary'
$tempRoot = ([IO.Path]::GetTempPath()).TrimEnd('\')
$dir = Join-Path $tempRoot "mmo-review-$runId"
$dbc = @('--no-defaults','--protocol=TCP','--host=127.0.0.1','--port=14876','-uroot','-N','-B','--raw')
$handles = @()
$verified = $false
$proc = $redisProcess = $null
New-Item -ItemType Directory -Path $dir | Out-Null
try {
    # The default error log lives inside the disposable data directory. Keep startup
    # diagnostics with the run even if the server exits before opening its port.
    & mysqld --no-defaults --console --initialize-insecure "--datadir=$dir" 2> "$logs\mysql-init.log"
    if ($LASTEXITCODE -ne 0) {
        Get-Content -LiteralPath "$logs\mysql-init.log" -Tail 20
        throw 'MySQL initialization failed'
    }
    $proc = Start-Process -FilePath (Get-Command mysqld).Source -WindowStyle Hidden -PassThru -ArgumentList @(
        '--no-defaults', ('--datadir="{0}"' -f $dir), '--port=14876', '--bind-address=127.0.0.1',
        '--mysqlx=OFF', '--skip-log-bin', '--innodb-buffer-pool-size=32M', '--secure-file-priv=NULL', '--console'
    ) -RedirectStandardOutput "$logs\mysqld.log" -RedirectStandardError "$logs\mysqld.err"
    $listening = $false
    for ($i = 0; $i -lt 40; $i++) {
        Start-Sleep -Milliseconds 400
        if ($proc.HasExited) { break }
        # On Windows mysqld may start a monitor whose child owns the socket.
        # Verify @@datadir below before migrations, tests or shutdown.
        if (Get-NetTCPConnection -State Listen -LocalPort 14876 -ErrorAction SilentlyContinue) {
            $listening = $true
            break
        }
    }
    if (!$listening) {
        Get-Content -LiteralPath "$logs\mysqld.err" -Tail 20
        throw 'Isolated MySQL did not start listening on port 14876'
    }
    $path = & mysql @dbc -e 'SELECT @@datadir'
    if ($LASTEXITCODE -ne 0 -or $proc.HasExited -or $path.TrimEnd('\') -ne $dir) { throw 'Unexpected MySQL data directory' }
    $verified = $true
    $env:MMO_GT_TMPDIR = $dir
    foreach ($database in @('mmo_regression','mmo_stack')) {
        foreach ($file in @('schema') + @(3..25 | ForEach-Object { "schema-m$_" })) {
            $sql = Get-Content -LiteralPath "$sqlSnapshot/$file.sql" -Encoding UTF8 -Raw
            $sql.Replace('`mmo`', ('`{0}`' -f $database)) | & mysql @dbc
            if ($LASTEXITCODE -ne 0) { throw "Migration failed in $file" }
        }
    }
    $redisProcess = Start-Process -FilePath "$bin\redis-server.exe" -WorkingDirectory $logs -WindowStyle Hidden -PassThru -ArgumentList @(
        '--bind','127.0.0.1','--port','14878','--save','""','--appendonly','no')
    Start-Sleep -Seconds 1
    $info = & "$bin\redis-cli.exe" -h 127.0.0.1 -p 14878 info server
    if ($redisProcess.HasExited -or ($info -notcontains "process_id:$($redisProcess.Id)")) { throw 'Unexpected Redis process' }
    $env:MMO_SELFTEST_MYSQL = 'Server=127.0.0.1;Port=14876;User ID=root;Database=mmo_regression;SslMode=None'
    $env:MMO_SELFTEST_REDIS = '127.0.0.1:14878'
    Invoke-Regression 'integrations'
    Invoke-LedgerAudit 'mmo_regression'

    # Prove the auditor also detects missing receipts, amounts and duplicate ledger entries.
    $audit = Get-Content -LiteralPath "$sqlSnapshot/audit-assets.sql" -Encoding UTF8 -Raw
    $fixture = @'
START TRANSACTION;
INSERT INTO shop_order(pid,tid,num,cost,commandId,delivered) VALUES (1,5004,1,10,'audit-missing',1);
UPDATE shop_order SET cost=cost+1 WHERE commandId IS NOT NULL AND pid<>1;
UPDATE bid_order SET price=price+1 WHERE status=1;
UPDATE trade_order SET amount=amount+1 WHERE status=1;
UPDATE mail_claim_batch SET expected=expected+1 WHERE orderId='partial';
UPDATE auction SET buyerMailId=sellerMailId WHERE deliveryTracked=1 AND status=1;
UPDATE auction SET sellerMailId=NULL WHERE deliveryTracked=1 AND status IN (2,3);
UPDATE mail m JOIN auction a ON m.id=a.sellerMailId SET m.attachment=NULL WHERE a.status=1;
UPDATE bid_order SET previousBid=previousBid+1 WHERE previousBidder>0 AND status=1;
INSERT INTO item_log(playerId,op,deltaCoin,createdAt,commandId,entryNo)
SELECT pid,1,-1,UNIX_TIMESTAMP(),commandId,99 FROM shop_order WHERE pid<>1 LIMIT 1;
'@
    $anomalies = @(($fixture + "`n" + $audit + "`nROLLBACK;") | & mysql @dbc mmo_regression)
    if ($LASTEXITCODE -ne 0 -or !($anomalies -match '^shop_order_receipt') -or
        !($anomalies -match '^auction_proceeds') -or !($anomalies -match '^auction_goods') -or
        !($anomalies -match '^auction_return') -or !($anomalies -match '^auction_duplicate_mail') -or
        !($anomalies -match '^auction_winner') -or !($anomalies -match '^auction_order_mail') -or
        !($anomalies -match '^claim_batch') -or !($anomalies -match '^claim_ledger') -or
        !($anomalies -match '^trade_escrow') -or !($anomalies -match '^trade_debit') -or
        !($anomalies -match '^trade_delivery') -or !($anomalies -match '^bid_amount') -or !($anomalies -match '^bid_refund') -or
        !(($anomalies -match '^shop_ledger') -notmatch 'audit-missing')) { throw 'Audit failed to detect test corruption' }
    Invoke-LedgerAudit 'mmo_regression'

    if ($DatabaseProfile) {
        foreach ($mode in @('batch','asset','batch-blocked','asset-blocked')) {
            $reportFile = Join-Path $logs "mysql-$mode.log"
            $worker = Start-Process -FilePath 'dotnet' -ArgumentList 'tests/Mmo.SelfTest/bin/Release/net8.0/Mmo.SelfTest.dll','--mysql-profile',$mode -WindowStyle Hidden -PassThru -RedirectStandardOutput $reportFile -RedirectStandardError "$logs\mysql-$mode.err"
            if (!$worker.WaitForExit(60000)) {
                $handles += $worker
                throw "MySQL profile timed out in $mode"
            }
            Get-Content -LiteralPath $reportFile -Encoding UTF8 | Select-String '^MYSQL'
            if (!(Test-RegressionResult $worker $reportFile "^MYSQL mode=$mode success=128 ")) {
                Get-Content -LiteralPath "$logs\mysql-$mode.err" -Tail 5
                throw "MySQL profile failed in $mode"
            }
        }
        Invoke-LedgerAudit 'mmo_regression'
    }
    if ($DataCapacity -or $CapacityOnly) {
        Invoke-DataCapacity
        Invoke-LedgerAudit 'mmo_regression'
        if ($CapacityOnly) {
            Write-Output 'All isolated capacity checks passed'
            return
        }
    }
    $env:MMO_MYSQL="$($env:MMO_SELFTEST_MYSQL.Replace('mmo_regression','mmo_stack'));MaximumPoolSize=8;Pooling=true;AllowPublicKeyRetrieval=True"
    $env:MMO_REDIS="$env:MMO_SELFTEST_REDIS,abortConnect=false,connectTimeout=3000,syncTimeout=3000"
    $env:MMO_DEBUG="1"
    $env:MMO_SCENE_LINES="1:0,2:0"
    $env:MMO_SCENE_DEDICATED_LINES = '1:0'
    $env:MMO_LOOPER = '2'
    if ($OnlineSteps) {
        $env:MMO_SCENE_LINES = if ($SingleScene) { '1:0' } else { '1:0,1:1,1:2,1:3' }
        $env:MMO_SCENE_DEDICATED_LINES = $env:MMO_SCENE_LINES
        $env:MMO_SCENE_CAPACITY = if ($SingleScene) { '6000' } else { '1500' }
        $env:MMO_LOOPER = if ($SingleScene) { '1' } else { '4' }
    }
    $env:MMO_ADVERTISE_HOST="127.0.0.1"
    $env:MMO_LOCAL_PUSH_PROBE = if ($OnlineProbe -and $OnlineSteps) { '1' } else { '0' }
    $env:MMO_GT_SPLIT = if ($Dual) { '1' } else { $null }
    $env:MMO_BASE_MULTI = if ($Dual) { '1' } else { $null }
    $env:MMO_BASE_NODE_ID = '1'
    $env:MMO_GATEWAY_PORT="7001"
    $env:MMO_GATEWAY_RPC_PORT="7002"
    $env:MMO_HTTP_PORT="8080"
    $env:MMO_SCENE_PORT="7202"
    $env:MMO_SCENE_SHUTDOWN_AFTER_MS = if ($Probe) { '20000' } else { $null }
    $servers = @{}
    $globalDir = Join-Path $root 'tools\GlobalTest\bin\Release\net8.0'
    $hostNames = if ($BaseDataCapacity) { @("DataHost","Base") } else { @("DataHost","Base","LineHost","SceneHost","CenterHost","TradeHost","ChatHost","ActivityHost","ShopHost","LifeHost","BattleHost","DungeonHost","HomeHost","Launcher","LoginHost") }
    $serviceMySql = $env:MMO_MYSQL
    foreach($name in $hostNames){
        $env:MMO_MYSQL = if ($name -eq 'DataHost') {
            $serviceMySql.Replace('MaximumPoolSize=8', "MaximumPoolSize=$DataPoolSize")
        } else { $serviceMySql }
        $base=Join-Path $root "src\Mmo.Server.$name\bin\Release\net8.0"
        $exe=if($name -eq 'Base'){"Mmo.Server.BaseHost.exe"}else{"Mmo.Server.$name.exe"}
        $p=Start-Process -FilePath (Join-Path $base $exe) -WorkingDirectory $base -PassThru -WindowStyle Hidden -RedirectStandardOutput "$logs\$name.log" -RedirectStandardError "$logs\$name.err"
        $handles+=$p
        $servers[$name] = $p
        if ($OnlineSceneMask -and $name -eq 'SceneHost') { $p.ProcessorAffinity = [IntPtr]$OnlineSceneMask }
        if ($OnlineGatewayMask -and $name -eq 'Launcher') { $p.ProcessorAffinity = [IntPtr]$OnlineGatewayMask }
        if ($name -eq 'TradeHost') { $tradeProcess = $p; $tradeDir = $base }
        if ($name -eq 'SceneHost') { $sceneProcess = $p; $sceneDir = $base }
        Start-Sleep -Milliseconds 350
    }
    if ($Dual) {
        $gatewayB = Join-Path $root 'src\Mmo.Server.Launcher\bin\Release\net8.0'
        $env:MMO_GATEWAY_PORT = '7011'
        $env:MMO_GATEWAY_RPC_PORT = '7012'
        $handles += Start-Process -FilePath "$gatewayB\Mmo.Server.Launcher.exe" -WorkingDirectory $gatewayB -WindowStyle Hidden -PassThru -RedirectStandardOutput "$logs\GatewayB.log" -RedirectStandardError "$logs\GatewayB.err"
        $env:MMO_GATEWAY_PORT = '7001'
        $env:MMO_GATEWAY_RPC_PORT = '7002'
    }
    Start-Sleep -Seconds 5
    foreach($handle in $handles){if($handle.HasExited){throw "server failed $($handle.Id)"}}
    if ($BaseDataCapacity) {
        $arguments = @('tests/Mmo.SelfTest/bin/Release/net8.0/Mmo.SelfTest.dll',
            '--base-data-capacity', $servers.Base.Id, $servers.DataHost.Id)
        if ($BaseDataRate) { $arguments += @($BaseDataRate, $BaseDataSeconds) }
        $driver = Start-Process -FilePath 'dotnet' -ArgumentList $arguments -PassThru -WindowStyle Hidden -RedirectStandardOutput "$logs\base-data.log" -RedirectStandardError "$logs\base-data.err"
        $handles += $driver
        if (!$driver.WaitForExit(600000)) { throw 'Base/Data capacity run timed out' }
        $completed = Test-RegressionResult $driver "$logs\base-data.log" '^BASE_DATA_END verified=True$'
        $rows = @(Get-Content "$logs\base-data.log" | Where-Object { $_.StartsWith('BASE_DATA ') } |
            ForEach-Object { $_.Substring(10) | ConvertFrom-Json })
        $rows | Export-Csv -LiteralPath "$logs\base-data.csv" -Encoding UTF8
        $rows | Format-Table mode,players,workers,method,targetPerSec,success,perSec,p99Ms,correctPlayers
        # Let both hosts write a final cumulative 10-second RPC histogram.
        Start-Sleep -Seconds 11
        Test-IsolatedWorkloadScope
        Invoke-LedgerAudit 'mmo_stack'
        $expectedRows = if ($BaseDataRate) { 3 } else { 30 }
        if (!$completed -or $rows.Count -ne $expectedRows -or ($rows | Where-Object { !$_.verified }) -or
            $servers.Base.HasExited -or $servers.DataHost.HasExited) {
            Get-Content -LiteralPath "$logs\base-data.err" -Tail 12
            throw 'Base/Data verification failed. Inspect base-data.log, Base.log and DataHost.log.'
        }
        Write-Output 'All isolated Base/Data checks passed'
        return
    }
    if ($Probe) {
        $globalDir = Join-Path $root 'tools\GlobalTest\bin\Release\net8.0'
        $test = Start-Process -FilePath "$globalDir\GlobalTest.exe" -ArgumentList '--isolation-probe' -WorkingDirectory $globalDir -PassThru -WindowStyle Hidden -RedirectStandardOutput "$logs\probe.log" -RedirectStandardError "$logs\probe.err"
        $handles += $test
        if (!$test.WaitForExit(45000)) { throw 'Isolation probe timeout' }
        Get-Content -LiteralPath "$logs\probe.log" -Tail 5
        if (!(Test-RegressionResult $test "$logs\probe.log" '^PROBE saved=true ') -or
            !(Select-String -LiteralPath "$logs\probe.log" -Pattern 'shopStillBlocked=true')) {
            Get-Content -LiteralPath "$logs\probe.err" -Tail 8
            throw 'Isolation probe failed'
        }
        if (!$sceneProcess.WaitForExit(15000) -or
            !(Test-RegressionResult $sceneProcess "$logs\SceneHost.log" 'BaseEgress .*failed=0 queue=0 outstanding=0')) {
            throw 'Graceful scene shutdown failed'
        }
        # 模拟提交成功、清理 Redis 待办前进程中断。新实例应按原版本确认且不再推进 posVersion。
        $replayQuery = "SELECT JSON_OBJECT('PlayerId',id,'Epoch',posEpoch,'Map',mapId,'X',CAST(posX AS DOUBLE),'Z',CAST(posZ AS DOUBLE)),posVersion FROM player WHERE posSeq=9223372036854775807 ORDER BY id LIMIT 1"
        $replay = & mysql @dbc mmo_stack -e $replayQuery
        if ($LASTEXITCODE -or !$replay) { throw 'Missing committed final position' }
        $json = ($replay -split "\t")[0]
        $added = $json | & "$bin\redis-cli.exe" -h 127.0.0.1 -p 14878 -x ZADD mmo:departures:pending 0
        if ($LASTEXITCODE -or $added -ne '1') { throw 'Failed to inject pending departure' }
        $env:MMO_SCENE_SHUTDOWN_AFTER_MS = $null
        $sceneProcess = Start-Process -FilePath "$sceneDir\Mmo.Server.SceneHost.exe" -WorkingDirectory $sceneDir -WindowStyle Hidden -PassThru -RedirectStandardOutput "$logs\SceneRestart.log" -RedirectStandardError "$logs\SceneRestart.err"
        $handles += $sceneProcess
        $servers['SceneHost'] = $sceneProcess
        Start-Sleep -Seconds 4
        if ($sceneProcess.HasExited) { throw 'Scene restart failed' }
        $pendingDepartures = & "$bin\redis-cli.exe" -h 127.0.0.1 -p 14878 ZCARD mmo:departures:pending
        $failedDepartures = & "$bin\redis-cli.exe" -h 127.0.0.1 -p 14878 SCARD mmo:departures:failed
        $confirmed = & mysql @dbc mmo_stack -e $replayQuery
        if ($LASTEXITCODE -or $confirmed -ne $replay -or $pendingDepartures -ne '0' -or $failedDepartures -ne '0') {
            throw 'Recovered departure changed position or left an unresolved entry'
        }
        Write-Output 'Departure replay confirmed, position and version unchanged'
    }
    if ($OnlineSteps) {
        $env:MMO_STRESS_COMBAT = '60'
        $env:MMO_STRESS_CHAT = '15'
        $env:MMO_STRESS_DUP_ENTER = '0'
        $env:MMO_STRESS_FRESH = '0'
        $env:MMO_STRESS_LIGHT = '0'
        $env:MMO_STRESS_CLUSTER = '0'
        $env:MMO_STRESS_FAST_MOVE = '0'
        $env:MMO_STRESS_HOME_RADIUS = '40'
        $botExe = Join-Path $root 'tools\Stress\bin\Release\net8.0\Mmo.Stress.exe'
        $load = Start-Process -FilePath $botExe -WorkingDirectory (Split-Path -Parent $botExe) -WindowStyle Hidden -PassThru -ArgumentList @('--online',$OnlineSteps,$OnlineRamp,$OnlineHoldSeconds) -RedirectStandardOutput "$logs\online.log" -RedirectStandardError "$logs\online.err"
        if ($OnlineBotMask) { $load.ProcessorAffinity = [IntPtr]$OnlineBotMask }
        Write-Output "ONLINE_CPU botMask=$OnlineBotMask sceneMask=$OnlineSceneMask gatewayMask=$OnlineGatewayMask"
        $handles += $load
        $watch = [Diagnostics.Stopwatch]::StartNew()
        $budget = $targets[-1] / $OnlineRamp + ($OnlineHoldSeconds + 35) * $targets.Count + 60
        $lowMemory = 0
        do {
            $finished = $load.WaitForExit(5000)
            if ($watch.Elapsed.TotalSeconds -gt $budget) { throw 'Online load timed out' }
            $memory = Get-CimInstance Win32_OperatingSystem
            $available = [int]($memory.FreePhysicalMemory / 1024)
            $headroom = [int]($memory.FreeVirtualMemory / 1024)
            $lowMemory = if ($available -lt 600 -or $headroom -lt 1536) { $lowMemory + 1 } else { 0 }
            if ($lowMemory -ge 2) { throw "Low memory, stopping load. Available MB $available, commit headroom MB $headroom" }
            $stamp = [DateTimeOffset]::Now.ToString('o')
            $samples = foreach ($service in @($servers.Values) + @($load,$redisProcess)) {
                $service.Refresh()
                if ($service.HasExited) {
                    if ($service.Id -eq $load.Id) { continue }
                    throw "Online load service exited pid=$($service.Id)"
                }
                [pscustomobject]@{
                    time = $stamp
                    pid = $service.Id
                    name = $service.ProcessName
                    cpuMs = [long]$service.TotalProcessorTime.TotalMilliseconds
                    workingSetBytes = $service.WorkingSet64
                    privateBytes = $service.PrivateMemorySize64
                    availableMB = $available
                    commitHeadroomMB = $headroom
                }
            }
            $samples | Export-Csv -LiteralPath "$logs\online-process.csv" -Append -Encoding UTF8
        } while (!$finished)
        $load.WaitForExit()
        $onlinePassed = Test-RegressionResult $load "$logs\online.log" "^ONLINE_END highestAttempt=$($targets[-1]) complete=True$"
        Get-Content "$logs\online.log" | Select-String '^(RAMP|HOLD|ONLINE_END) '
        # Allow disconnect saves and asynchronous deliveries to drain before the final SQL audit.
        Start-Sleep -Seconds 20
        $counts = & mysql @dbc mmo_stack -e 'SELECT COUNT(*), SUM(posVersion>0), SUM(assetVersion>0) FROM player'
        if ($LASTEXITCODE) { throw 'Online player audit query failed' }
        $counts | Set-Content "$logs\online-player-counts.tsv"
        Write-Output "Players, saved positions, versioned assets = $counts"
        $finalCount = & mysql @dbc mmo_stack -e 'SELECT COUNT(*) FROM player WHERE posEpoch>0 AND posSeq=9223372036854775807 AND posVersion>0'
        if ($LASTEXITCODE) { throw 'Final position audit failed' }
        $pendingDepartures = & "$bin\redis-cli.exe" -h 127.0.0.1 -p 14878 ZCARD mmo:departures:pending
        $failedDepartures = & "$bin\redis-cli.exe" -h 127.0.0.1 -p 14878 SCARD mmo:departures:failed
        $departureReport = "finalPositions=$finalCount pending=$pendingDepartures conflicts=$failedDepartures"
        Write-Output $departureReport
        $departureReport | Set-Content "$logs\departures.log"
        if ($finalCount -ne "$($targets[-1])" -or $pendingDepartures -ne '0' -or $failedDepartures -ne '0') {
            $onlinePassed = $false
        }
    } else {
        $client=Start-Process -FilePath "$root\tools\GlobalTest\bin\Release\net8.0\GlobalTest.exe" -WorkingDirectory "$root\tools\GlobalTest\bin\Release\net8.0" -PassThru -WindowStyle Hidden -RedirectStandardOutput "$logs\GlobalTest.log" -RedirectStandardError "$logs\GlobalTest.err"
        $handles+=$client
        if(!$client.WaitForExit(150000)){throw "GlobalTest timeout"}
        Get-Content -LiteralPath "$logs\GlobalTest.log" -Encoding UTF8 | Select-String 'RESULT|\[FAIL\]|\[SKIP\]|\[x\]'
        Get-Content -LiteralPath "$logs\GlobalTest.err" -Encoding UTF8 -Tail 6
        if (!(Test-RegressionResult $client "$logs\GlobalTest.log" '^RESULT pass=[1-9][0-9]* fail=0 skip=0$')) {
            throw 'GlobalTest failure, skip or missing result'
        }
    }
    if ($Probe) {
        if ($RestartTrade) { $env:MMO_GT_TRADE_RESTART = Join-Path $logs 'trade-restart' }
        $bidTest = Start-Process -FilePath "$globalDir\GlobalTest.exe" -ArgumentList '--bid-probe' -WorkingDirectory $globalDir -PassThru -WindowStyle Hidden -RedirectStandardOutput "$logs\bid-probe.log" -RedirectStandardError "$logs\bid-probe.err"
        $handles += $bidTest
        if ($RestartTrade) {
            $marker = $env:MMO_GT_TRADE_RESTART
            $deadline = [DateTime]::UtcNow.AddSeconds(35)
            while (!(Test-Path -LiteralPath "$marker.ready")) {
                if ($bidTest.HasExited -or [DateTime]::UtcNow -gt $deadline) { throw 'Missing pending bid signal' }
                Start-Sleep -Milliseconds 100
            }
            $lot = [long](Get-Content -LiteralPath "$marker.ready" -Raw)
            $pending = & mysql @dbc mmo_stack -e "SELECT COUNT(*) FROM bid_order WHERE auctionId=$lot AND status=0"
            if ($LASTEXITCODE -ne 0 -or $pending -ne '1') { throw 'Missing durable bid before restart' }
            $listing = & mysql @dbc mmo_stack -e "SELECT COUNT(*) FROM trade_order WHERE commandId='trd-restart-listing' AND status=0"
            if ($LASTEXITCODE -ne 0 -or $listing -ne '1') { throw 'Missing durable listing before restart' }
            $claims = & mysql @dbc mmo_stack -e "SELECT COUNT(*) FROM trade_order WHERE claimOrderId='restart-claims' AND status=0"
            if ($LASTEXITCODE -ne 0 -or $claims -ne '2') { throw 'Missing durable claims before restart' }
            if ($tradeProcess.HasExited) { throw 'Trade exited before fault injection' }
            $tradeProcess.Kill()
            if (!$tradeProcess.WaitForExit(3000)) { throw 'Trade shutdown timeout' }
            $tradeProcess = Start-Process -FilePath "$tradeDir\Mmo.Server.TradeHost.exe" -WorkingDirectory $tradeDir -PassThru -WindowStyle Hidden -RedirectStandardOutput "$logs\TradeRestart.log" -RedirectStandardError "$logs\TradeRestart.err"
            $handles += $tradeProcess
            $deadline = [DateTime]::UtcNow.AddSeconds(8)
            while (!(Select-String -LiteralPath "$logs\TradeRestart.log" -Pattern 'restoredBids=1 restoredTrades=3$' -Quiet)) {
                if ($tradeProcess.HasExited -or [DateTime]::UtcNow -gt $deadline) { throw 'Trade did not restore outstanding bid' }
                Start-Sleep -Milliseconds 100
            }
            Set-Content -LiteralPath "$marker.done" -Value 'restored'
            Write-Output "Restarted Trade while auction $lot was pending"
        }
        if (!$bidTest.WaitForExit(50000)) { throw 'Bid probe timeout' }
        Get-Content -LiteralPath "$logs\bid-probe.log" -Tail 5
        if (!(Test-RegressionResult $bidTest "$logs\bid-probe.log" '^PROBE bidRecoveredMs=.+ charges=1$')) {
            Get-Content -LiteralPath "$logs\bid-probe.err" -Tail 8
            throw 'Bid probe failed'
        }
    }
    if ($Smoke) {
        $assetTest = Start-Process -FilePath "$globalDir\GlobalTest.exe" -ArgumentList '--asset-probe' -WorkingDirectory $globalDir -WindowStyle Hidden -PassThru -RedirectStandardOutput "$logs\asset-probe.log" -RedirectStandardError "$logs\asset-probe.err"
        $handles += $assetTest
        if (!$assetTest.WaitForExit(90000)) { throw 'Asset probe timeout' }
        Get-Content -LiteralPath "$logs\asset-probe.log" -Tail 3
        if (!(Test-RegressionResult $assetTest "$logs\asset-probe.log" '^ASSET samples=256 ')) {
            Get-Content -LiteralPath "$logs\asset-probe.err" -Tail 5
            throw 'Asset probe failed'
        }
        foreach ($mode in @('shop','bid')) {
            $wl = Start-Process -FilePath 'dotnet' -ArgumentList 'tools/WriteLoad/bin/Release/net8.0/Mmo.WriteLoad.dll','8080','8','6',$mode,"wl$mode",'7201','7205' -WindowStyle Hidden -Wait -PassThru -RedirectStandardOutput "$logs\$mode.log" -RedirectStandardError "$logs\$mode.err"
            $ok = Test-RegressionResult $wl "$logs\$mode.log" '^SUMMARY .* other=0 '
            Get-Content -LiteralPath "$logs\$mode.log" -Encoding UTF8 | Select-String '^(SUMMARY|RESPONSE)'
            if (!$ok) {
                throw "WriteLoad failure or transport error in $mode"
            }
        }
    }
    if ($SoakSeconds -gt 0) {
        $services = @($handles | Where-Object { !$_.HasExited })
        $expectedServices = if ($Dual) { 16 } else { 15 }
        if ($services.Count -ne $expectedServices) { throw "Expected $expectedServices running game processes for soak" }
        $env:MMO_STRESS_COMBAT = '100'
        $env:MMO_STRESS_CHAT = '5'
        $env:MMO_STRESS_MIX = '2'
        $sceneLog = if ($Probe) { 'SceneRestart.log' } else { 'SceneHost.log' }
        $botExe = Join-Path $root 'tools\Stress\bin\Release\net8.0\Mmo.Stress.exe'
        $meta = [ordered]@{
            seconds = $SoakSeconds
            bots = $SoakBots
            rampPerSec = $SoakRamp
            combatPercent = 100
            chatSeconds = 5
            mixSeconds = 2
            startedUtc = [DateTime]::UtcNow.ToString('o')
            services = @($services | Select-Object Id,ProcessName)
            sceneLog = $sceneLog
            build = 'Release'
            dual = [bool]$Dual
        }
        $meta | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath "$logs\soak.json" -Encoding UTF8
        $inputFile = [IO.File]::Open("$logs\$sceneLog", 'Open', 'Read', 'ReadWrite')
        $null = $inputFile.Seek(0, 'End')
        $reader = [IO.StreamReader]::new($inputFile)
        $frames = 0
        try {
            $load = Start-Process -FilePath $botExe -WorkingDirectory (Split-Path -Parent $botExe) -WindowStyle Hidden -PassThru -ArgumentList @('8080',"$SoakBots","$SoakSeconds","$SoakRamp",'soak') -RedirectStandardOutput "$logs\soak.log" -RedirectStandardError "$logs\soak.err"
            $handles += $load
            $stopwatch = [Diagnostics.Stopwatch]::StartNew()
            do {
                $finished = $load.WaitForExit(5000)
                if ($stopwatch.Elapsed.TotalSeconds -gt $SoakSeconds + 60) { throw 'Soak client timed out' }
                $elapsed = $stopwatch.ElapsedMilliseconds
                $samples = foreach ($service in $services) {
                    $service.Refresh()
                    if ($service.HasExited) { throw "Soak service exited pid=$($service.Id)" }
                    [pscustomobject]@{
                        elapsedMs = $elapsed
                        pid = $service.Id
                        name = $service.ProcessName
                        cpuMs = [long]$service.TotalProcessorTime.TotalMilliseconds
                        workingSetBytes = $service.WorkingSet64
                        privateBytes = $service.PrivateMemorySize64
                        threads = $service.Threads.Count
                    }
                }
                $samples | Export-Csv -LiteralPath "$logs\soak-process.csv" -Append -Encoding UTF8
                while (($line = $reader.ReadLine()) -ne $null) {
                    if ($line -match '\[frame\].*p95ms=.*p99ms=.*inboxMax=.*gcN=') { $frames++ }
                    if ($line -match '\[(frame|downlink|pool)\]') {
                        Add-Content -LiteralPath "$logs\soak-scene.log" -Value $line -Encoding UTF8
                    }
                }
            } while (!$finished)
        } finally { $reader.Dispose() }
        $summary = "^SUMMARY conn=$SoakBots connFail=0 loginFail=0 err=0 entered=$SoakBots lost=0 .*recv=[1-9][0-9]* .*mix=[1-9][0-9]*"
        Get-Content -LiteralPath "$logs\soak.log" -Encoding UTF8 | Select-String '^SUMMARY'
        if ($frames -lt 1 -or $elapsed -lt ($SoakSeconds * 1000) -or !(Test-RegressionResult $load "$logs\soak.log" $summary)) {
            Get-Content -LiteralPath "$logs\soak.err" -Tail 5
            throw 'Soak failed or ended without all clients and frame metrics'
        }
        Write-Output "SOAK seconds=$SoakSeconds bots=$SoakBots frameWindows=$frames"
        Invoke-LedgerAudit 'mmo_stack'
    }
    if ($Recovery) {
        $env:MMO_GT_RECOVERY_DIR = $logs
        $fault = Start-Process -FilePath "$globalDir\GlobalTest.exe" -ArgumentList '--recovery-probe' -WorkingDirectory $globalDir -WindowStyle Hidden -PassThru -RedirectStandardOutput "$logs\recovery.log" -RedirectStandardError "$logs\recovery.err"
        $handles += $fault
        foreach ($phase in @('before-commit','after-commit','redis-down','redis-up')) {
            $deadline = [DateTime]::UtcNow.AddSeconds(60)
            while (!(Test-Path -LiteralPath "$logs\$phase.ready")) {
                if ($fault.HasExited -or [DateTime]::UtcNow -gt $deadline) {
                    Get-Content -LiteralPath "$logs\recovery.err" -Tail 8
                    throw "Missing recovery signal at $phase"
                }
                Start-Sleep -Milliseconds 100
            }
            if ($phase -in @('before-commit','after-commit')) {
                $restart = @('DataHost','Base')
                if ($phase -eq 'after-commit') { $restart += 'SceneHost' }
                foreach ($serverName in $restart) {
                    $child = $servers[$serverName]
                    if (!$child -or $child.HasExited) { throw "Lost test process $serverName" }
                    $child.Kill()
                    if (!$child.WaitForExit(4000)) { throw "Could not stop $serverName" }
                }
                foreach ($serverName in $restart) {
                    $base = Join-Path $root "src\Mmo.Server.$serverName\bin\Release\net8.0"
                    $exe = if ($serverName -eq 'Base') { 'Mmo.Server.BaseHost.exe' } else { "Mmo.Server.$serverName.exe" }
                    $child = Start-Process -FilePath (Join-Path $base $exe) -WorkingDirectory $base -WindowStyle Hidden -PassThru -RedirectStandardOutput "$logs\$phase-$serverName.log" -RedirectStandardError "$logs\$phase-$serverName.err"
                    $handles += $child
                    $servers[$serverName] = $child
                    Start-Sleep -Milliseconds 600
                }
                Start-Sleep -Seconds 2
                foreach ($serverName in $restart) {
                    if ($servers[$serverName].HasExited) { throw "Restart failed for $serverName" }
                }
            } elseif ($phase -eq 'redis-down') {
                if ($redisProcess.HasExited) { throw 'Lost isolated Redis before disconnect test' }
                $redisProcess.Kill()
                if (!$redisProcess.WaitForExit(4000)) { throw 'Redis did not stop' }
                Start-Sleep -Seconds 1
            } else {
                $redisProcess = Start-Process -FilePath "$bin\redis-server.exe" -WorkingDirectory $logs -WindowStyle Hidden -PassThru -ArgumentList @(
                    '--bind','127.0.0.1','--port','14878','--save','""','--appendonly','no')
                Start-Sleep -Seconds 1
                $info = & "$bin\redis-cli.exe" -h 127.0.0.1 -p 14878 info server
                if ($redisProcess.HasExited -or $info -notcontains "process_id:$($redisProcess.Id)") { throw 'Unexpected Redis after restart' }
                Start-Sleep -Seconds 10
            }
            Set-Content -LiteralPath "$logs\$phase.done" -Value 'ready'
        }
        if (!$fault.WaitForExit(35000)) { throw 'Recovery probe timeout' }
        Get-Content -LiteralPath "$logs\recovery.log" -Encoding UTF8 | Select-String '^(FAULT|HEALTH|RECOVERY)'
        if (!(Test-RegressionResult $fault "$logs\recovery.log" '^RECOVERY .*charges=1 pickups=1 pending=0')) {
            Get-Content -LiteralPath "$logs\recovery.err" -Tail 8
            throw 'Recovery probe failed'
        }
    }
    if ($Dual) {
        $baseB = Join-Path $root 'src\Mmo.Server.Base\bin\Release\net8.0'
        $env:MMO_BASE_NODE_ID = '3'
        $nodeB = Start-Process -FilePath "$baseB\Mmo.Server.BaseHost.exe" -ArgumentList '7301' -WorkingDirectory $baseB -WindowStyle Hidden -PassThru -RedirectStandardOutput "$logs\BaseB.log" -RedirectStandardError "$logs\BaseB.err"
        $handles += $nodeB
        Start-Sleep -Seconds 3
        if ($nodeB.HasExited) { throw 'Second Base failed to start' }
        $multi = Start-Process -FilePath "$globalDir\GlobalTest.exe" -ArgumentList '--dual-probe' -WorkingDirectory $globalDir -WindowStyle Hidden -PassThru -RedirectStandardOutput "$logs\dual.log" -RedirectStandardError "$logs\dual.err"
        $handles += $multi
        if (!$multi.WaitForExit(45000)) { throw 'Dual probe timeout' }
        Get-Content -LiteralPath "$logs\dual.log" -Tail 5
        if (!(Test-RegressionResult $multi "$logs\dual.log" '^DUAL .*charges=1 grants=2')) {
            Get-Content -LiteralPath "$logs\dual.err" -Tail 8
            throw 'Dual probe failed'
        }
    }
    Test-IsolatedWorkloadScope
    Invoke-LedgerAudit 'mmo_stack'
    $coverage = Get-Content -LiteralPath "$sqlSnapshot/audit-coverage.sql" -Raw -Encoding UTF8
    $coverageRows = @($coverage | & mysql @dbc mmo_stack)
    if ($LASTEXITCODE -ne 0 -or $coverageRows.Count -lt 4) { throw 'Missing audit coverage' }
    $coverageRows | Set-Content -LiteralPath "$logs\audit-coverage.tsv" -Encoding UTF8
    $manual = Get-Content -LiteralPath "$sqlSnapshot/review-pending.sql" -Raw -Encoding UTF8
    $pendingOrders = @($manual | & mysql @dbc mmo_stack)
    if ($LASTEXITCODE -ne 0) { throw 'Pending order review failed' }
    $pendingOrders | Set-Content -LiteralPath "$logs\pending.log"
    Write-Output "Pending orders (first 100): $($pendingOrders.Count)"
    $volume = Get-Content -LiteralPath "$sqlSnapshot/receipt-volume.sql" -Raw -Encoding UTF8
    $report = @($volume | & mysql @dbc mmo_stack)
    if ($LASTEXITCODE -ne 0 -or $report.Count -eq 0) { throw 'Receipt report failed' }
    $report | Set-Content -LiteralPath "$logs\receipt-volume.tsv" -Encoding UTF8
    if ($OnlineSteps) {
        # Emit the CSVs even for a failed load. A connected client can still receive RPC errors.
        & "$PSScriptRoot/measure-online.ps1" -LogDirectory $logs -Verify
        if (!$onlinePassed -or $pendingOrders.Count -gt 0) {
            throw 'Online target missed, client error or pending orders. Check online.log, online.err and pending.log.'
        }
    }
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
        if ($PSVersionTable.PSVersion.Major -ge 7) { $proc.Kill($true) }
        else { $proc.Kill() }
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
