# Read the isolated stack logs. Only completed holds contribute observations.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$LogDirectory, [switch]$Verify)
$ErrorActionPreference = 'Stop'
$dir = (Resolve-Path -LiteralPath $LogDirectory).Path
$rows = @(Get-Content -LiteralPath "$dir\online.log" -Encoding UTF8 | Where-Object { $_.StartsWith('ONLINE ') } |
    ForEach-Object { $_.Substring(7) | ConvertFrom-Json })
if (!$rows.Count) { throw 'No completed online hold found' }
$processes = Import-Csv -LiteralPath "$dir\online-process.csv"
$scene = Select-String -LiteralPath "$dir\SceneHost.log" -Pattern '\[frame\] map=1 |\[downlink\] pending=|\[downlink\.shard\] key=|\[egress\] posted='
$gateway = Select-String -LiteralPath "$dir\Launcher.log" -Pattern '\[stats\] sessions='
$ops = [Collections.Generic.List[object]]::new()

function Get-OnlineWindow($Lines, [datetime]$Start, [datetime]$Finish, [int]$WarmupMs) {
    foreach ($record in $Lines) {
        $line = $record.Line
        if ($line -notmatch '^\[(\d\d:\d\d:\d\d\.\d\d\d)\]') { continue }
        $stamp = $Start.Date + [TimeSpan]::Parse($Matches[1])
        if ($stamp -lt $Start.AddHours(-12)) { $stamp = $stamp.AddDays(1) }
        if ($stamp -ge $Start.AddMilliseconds($WarmupMs) -and $stamp -le $Finish) { $line }
    }
}
function Get-OnlineMetric($Lines, [string]$Field) {
    foreach ($line in $Lines) {
        if ($line -match "(?:^|\s)$Field=(\d+)") { [long]$Matches[1] }
    }
}

# Keep the original whole-run checks. Snapshot times are sample boundaries, not exact loss timestamps.
$shards = [Collections.Generic.List[object]]::new()
$delivery = foreach ($record in $scene) {
    if ($record.Line -notmatch '^\[(\d\d:\d\d:\d\d\.\d\d\d)\].*\[downlink(\.shard)?\] (?:pending|key)=') { continue }
    $time = $Matches[1]
    $isShard = [bool]$Matches[2]
    $firstHold = ([DateTimeOffset]$rows[0].start).LocalDateTime
    $stamp = $firstHold.Date + [TimeSpan]::Parse($time)
    if ($stamp -lt $firstHold.AddHours(-12)) { $stamp = $stamp.AddDays(1) }
    if ($stamp -gt $firstHold.AddHours(12)) { $stamp = $stamp.AddDays(-1) }
    $phase = 'exit'
    $target = $rows[-1].target
    foreach ($hold in $rows) {
        $target = $hold.target
        if ($stamp -lt ([DateTimeOffset]$hold.start).LocalDateTime) { $phase = 'ramp'; break }
        if ($stamp -le ([DateTimeOffset]$hold.finish).LocalDateTime) { $phase = 'hold'; break }
    }
    $entry = [ordered]@{ stamp = $time; phase = $phase; target = $target }
    if ($isShard) {
        foreach ($m in [regex]::Matches($record.Line, '(?:^|\s)(\w+)=(\S+)')) {
            $entry[$m.Groups[1].Value] = $m.Groups[2].Value
        }
        $shards.Add([pscustomobject]$entry)
        continue
    }
    foreach ($key in 'routes','pending','sendQ','items','batches','dropped','criticalDrop','qDrop','qCritical',
        'sqDrop','sqRejected','shed','stale','invalidItems','rpcFailed','rpcUnknown','gwStale','gwRejected',
        'gwFaults','resyncAck','resyncFailed','resyncStale','encodeFail','stoppedRoutes','offlineSkipped','expired','ageShed') {
        $entry[$key] = Get-OnlineMetric $record.Line $key
    }
    [pscustomobject]$entry
}
$delivery | Export-Csv -LiteralPath "$dir\online-downlink.csv" -Encoding UTF8
if ($shards.Count) { $shards | Export-Csv -LiteralPath "$dir\online-downlink-shards.csv" -Encoding UTF8 }

$summary = foreach ($row in $rows) {
    $start = ([DateTimeOffset]$row.start).LocalDateTime
    $finish = ([DateTimeOffset]$row.finish).LocalDateTime
    # The scene emits 5 s windows. Ignore the first partial window after ramp-up.
    $lines = @(Get-OnlineWindow $scene $start $finish 5000)
    $frames = @($lines | Where-Object { $_ -match '\[frame\]' })
    $routes = @($lines | Where-Object { $_ -match '\[downlink\]' })
    $drops = @(Get-OnlineMetric $routes 'dropped')
    # Include the first (possibly partial) window as a separate observation. Keep the
    # warmed-up delta below so a short burst just after login remains distinguishable.
    $holdSamples = @($delivery | Where-Object { $_.target -eq $row.target -and $_.phase -eq 'hold' })
    $egress = @($lines | Where-Object { $_ -match '\[egress\]' })
    $sessions = @(Get-OnlineWindow $gateway $start $finish 0)
    $samples = @($processes | Where-Object {
        $t = ([DateTimeOffset]$_.time).LocalDateTime
        $t -ge $start -and $t -le $finish
    })
    $ticks = @($samples | Group-Object time)
    if (!$frames.Count -or !$sessions.Count -or !$routes.Count -or !$egress.Count -or
        $drops.Count -ne $routes.Count -or $ticks.Count -lt 2) {
        throw "Missing service samples for target $($row.target)"
    }
    $cpu = @{}
    foreach ($group in ($samples | Group-Object name)) {
        $a = $group.Group[0]
        $b = $group.Group[-1]
        $ms = (([DateTimeOffset]$b.time) - ([DateTimeOffset]$a.time)).TotalMilliseconds
        if ($a.pid -ne $b.pid -or $ms -le 0) { throw "Incomplete process history $($group.Name)" }
        $cpu[$group.Name] = ([long]$b.cpuMs - [long]$a.cpuMs) / $ms
    }
    $cores = ($cpu.Keys | Where-Object { $_ -like 'Mmo.Server.*' } |
        ForEach-Object { $cpu[$_] } | Measure-Object -Sum).Sum
    $rss = foreach ($tick in $ticks) {
        ($tick.Group | Where-Object name -like 'Mmo.Server.*' | Measure-Object -Property workingSetBytes -Sum).Sum
    }
    foreach ($op in $row.operations.psobject.Properties) {
        foreach ($code in $op.Value.counts.psobject.Properties) {
            $ops.Add([pscustomobject]@{
                Target = $row.target
                Operation = $op.Name
                ResultCode = $code.Name
                Count = $code.Value
                SuccessP99Ms = if ($code.Name -eq '0') { $op.Value.p99Ms } else { $null }
            })
        }
    }
    [pscustomobject]@{
        Target = $row.target
        HoldSec = [Math]::Round($row.elapsed, 2)
        MinOnline = $row.min
        EndOnline = $row.live
        MinGatewaySessions = (Get-OnlineMetric $sessions 'sessions' | Measure-Object -Minimum).Minimum
        MinScenePlayers = (Get-OnlineMetric $routes '玩家' | Measure-Object -Minimum).Minimum
        SceneCounts = ($row.scenes.psobject.Properties | Sort-Object Name | ForEach-Object { $_.Value }) -join '/'
        LostTotal = $row.lost
        ErrorsTotal = $row.errors
        LoginFailedTotal = $row.loginFail
        ConnectFailedTotal = $row.connFail
        OrderErrorsTotal = $row.orderErrors
        LoginP99Ms = $row.loginP99
        EnterP99Ms = $row.enterP99
        Responses = $row.requests
        Success = $row.success
        NonSuccess = $row.requests - $row.success
        Timeouts = $row.timeouts
        SuccessPerSec = [Math]::Round($row.success / $row.elapsed, 1)
        SuccessP99Ms = $row.p99Ms
        PushSamples = $row.downlink.count
        PushInvalid = $row.downlink.invalid
        PushP50Ms = $row.downlink.p50
        PushP95Ms = $row.downlink.p95
        PushP99Ms = $row.downlink.p99
        PushOver50 = $row.downlink.over50
        PushPerSecond = if ($row.downlink.count -gt 0) { [Math]::Round($row.downlink.count / $row.elapsed, 1) }
        PushOver50Pct = if ($row.downlink.count -gt 0) { [Math]::Round(100.0 * $row.downlink.over50 / $row.downlink.count, 3) }
        PushWithin50Ms = if ($row.downlink.count -gt 0) { $row.downlink.invalid -eq 0 -and $row.downlink.p99 -le 50 }
        SceneToGatewayP99Ms = $row.downlink.sceneToGatewayP99
        GatewayToBotP99Ms = $row.downlink.gatewayToBotP99
        FrameWindows = $frames.Count
        MaxWindowP99Ms = (Get-OnlineMetric $frames 'p99ms' | Measure-Object -Maximum).Maximum
        Frames = (Get-OnlineMetric $frames 'frames' | Measure-Object -Sum).Sum
        Over50Ms = (Get-OnlineMetric $frames 'over50' | Measure-Object -Sum).Sum
        MaxInbox = (Get-OnlineMetric $frames 'inboxMax' | Measure-Object -Maximum).Maximum
        MaxDownlinkQueue = (Get-OnlineMetric $routes 'sendQ' | Measure-Object -Maximum).Maximum
        # Cumulative counter includes the ramp. Delta covers only the sampled stable interval.
        DownlinkDropTotal = $drops[-1]
        FirstHoldSampleDropped = if ($holdSamples.Count) { $holdSamples[0].dropped }
        HoldSampleDropIncrease = if ($holdSamples.Count -ge 2) { $holdSamples[-1].dropped - $holdSamples[0].dropped }
        SampledDropIncrease = $drops[-1] - $drops[0]
        CriticalDropTotal = (Get-OnlineMetric $routes 'criticalDrop' | Measure-Object -Maximum).Maximum
        EgressFailedTotal = (Get-OnlineMetric $egress 'failed' | Measure-Object -Maximum).Maximum
        EgressDroppedTotal = (Get-OnlineMetric $egress 'dropped' | Measure-Object -Maximum).Maximum
        MaxEgressQueue = (Get-OnlineMetric $egress 'queue' | Measure-Object -Maximum).Maximum
        Sent = $row.sent
        Received = $row.received
        Moves = $row.moves
        Attacks = $row.attacks
        Damage = $row.damage
        ChatSent = $row.chat
        ChatReplies = $row.chatAck
        ChatRejected = $row.chatRejected
        PickupRequests = $row.pickups
        Picked = $row.picked
        PickupRejected = $row.pickupRejected
        ServerCores = [Math]::Round($cores, 2)
        SceneCores = [Math]::Round($cpu['Mmo.Server.SceneHost'], 2)
        GatewayCores = [Math]::Round($cpu['Mmo.Server.Launcher'], 2)
        ClientCores = [Math]::Round($cpu['Mmo.Stress'], 2)
        PeakServerWorkingSetMiB = [Math]::Round(($rss | Measure-Object -Maximum).Maximum / 1MB)
        MinAvailableMiB = ($samples | Measure-Object -Property availableMB -Minimum).Minimum
    }
}
$ops | Export-Csv -LiteralPath "$dir\online-business.csv" -Encoding UTF8
$summary | Export-Csv -LiteralPath "$dir\online-summary.csv" -Encoding UTF8
$summary | Format-Table Target,MinOnline,MinGatewaySessions,MinScenePlayers,Success,NonSuccess,Timeouts,SuccessP99Ms,MaxWindowP99Ms

if ($Verify) {
    $issues = [Collections.Generic.List[string]]::new()
    foreach ($s in $summary) {
        if ($s.MinOnline -ne $s.Target -or $s.EndOnline -ne $s.Target -or
            $s.MinGatewaySessions -ne $s.Target -or $s.MinScenePlayers -ne $s.Target -or
            $s.ErrorsTotal -or $s.LostTotal -or $s.OrderErrorsTotal -or $s.LoginFailedTotal -or $s.ConnectFailedTotal) {
            $issues.Add("target $($s.Target) online or client check failed")
        }
        if (!$s.Success -or $s.NonSuccess -or $s.ChatRejected -or $s.PickupRejected) {
            $issues.Add("target $($s.Target) success=$($s.Success)/$($s.Responses) chatRejected=$($s.ChatRejected) pickupRejected=$($s.PickupRejected)")
        }
    }
    $last = $scene | Where-Object { $_.Line -match '\[downlink\]' } | Select-Object -Last 1
    $remaining = Get-OnlineMetric $last.Line '玩家'
    $counts = (Get-Content -LiteralPath "$dir\online-player-counts.tsv" -Raw).Trim().Split("`t")
    $expected = $rows[-1].target
    if ($remaining -ne 0 -or $counts[0] -ne "$expected" -or $counts[1] -ne "$expected") {
        $issues.Add("after logout target=$expected players=$($counts[0]) savedPositions=$($counts[1]) stillInScene=$remaining")
    }
    $dropped = Get-OnlineMetric $last.Line 'dropped'
    $critical = Get-OnlineMetric $last.Line 'criticalDrop'
    if ($dropped -ne 0 -or $critical -ne 0 -or ($summary | Where-Object { $_.EgressFailedTotal -or $_.EgressDroppedTotal })) {
        $issues.Add("check scene delivery: cumulative dropped=$dropped criticalDrop=$critical")
    }
    # The gateway counters also cover ramp-up and the disconnect burst outside the holds.
    $rpc = Select-String -LiteralPath "$dir\Launcher.log" -Pattern '\[perf\] client/(\S+) n=\d+ timeout=(\d+) reject=(\d+) failed=(\d+)'
    $failed = foreach ($record in $rpc) {
        $fields = $record.Matches[0].Groups
        if ($fields[2].Value -ne '0' -or $fields[3].Value -ne '0' -or $fields[4].Value -ne '0') {
            $fields[1].Value
        }
    }
    if ($failed) { $issues.Add("gateway RPC errors: $(($failed | Sort-Object -Unique) -join ', ')") }
    if ($issues.Count) { throw "Online checks failed. $($issues -join '. '). See online-summary.csv and online-business.csv." }
}
