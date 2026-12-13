# Use a dedicated pwsh process. All services bind to loopback and the disposable Redis instance is independent.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('scene','gateway','up','duplex','linked')][string]$Mode,
    [Parameter(Mandatory)][ValidatePattern('^[1-9][0-9]{3,6}(,[1-9][0-9]{3,6}){0,14}$')][string]$Rates,
    [ValidateRange(5,60)][int]$Seconds=20,
    [string]$RedisBin='',
    [switch]$CheckOrder,
    [ValidateRange(0,30)][int]$SlowLaneMs=0,
    [switch]$SkipBuild
)
$ErrorActionPreference='Stop'
Set-Location (Join-Path $PSScriptRoot '..')
if(!$RedisBin){$RedisBin=Join-Path $PWD '.tmp/redis'}
$Mode=$Mode.ToLowerInvariant()
$steps=[int[]]$Rates.Split(',')
foreach($rate in $steps){
    if($rate*$Seconds -ge 33554432 -or ($Mode -eq 'up' -and ($rate -gt 100000 -or $rate%1000)) -or ($Mode -in 'scene','linked' -and $rate%80)){
        throw 'A stage must fit in 25 sequence bits. Scene rates must be multiples of 80, up multiples of 1000 up to 100000.'
    }
}
if ($CheckOrder -and $Mode -notin 'scene','linked') {throw 'CheckOrder needs a scene producer'}
if ($SlowLaneMs -and ($Mode -ne 'linked' -or $env:MMO_GATEWAY_PUSH_LANES -ne '4')) {
    throw 'SlowLaneMs requires linked mode with MMO_GATEWAY_PUSH_LANES=4'
}
$env:MMO_PATH_SLOW_LANE_MS=[string]$SlowLaneMs
$env:MMO_PATH_CHECK_ORDER=if($CheckOrder){'1'}else{'0'}
$env:MMO_TEST_SKIP_RANK='1'
$env:MMO_REDIS='127.0.0.1:14879,abortConnect=false'
$env:MMO_ADVERTISE_HOST='127.0.0.1'
$env:MMO_PERF='0'
$env:DOTNET_ROLL_FORWARD='LatestMajor'
$dir=Join-Path $PWD ('.tmp/logs/path-'+$Mode+'-'+[guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $dir | Out-Null
Write-Output "Logs stored in $dir"
if(!$SkipBuild){
    dotnet build tools/PathCapacity/PathCapacity.csproj -c Release -m:3 -nodeReuse:false /p:UseSharedCompilation=false -v:q
    if($LASTEXITCODE){throw 'Build failed'}
}
$exe=(Resolve-Path 'tools/PathCapacity/bin/Release/net8.0/PathCapacity.exe').Path
$redis=$null
try{
    $redis=Start-Process -FilePath "$RedisBin/redis-server.exe" -WindowStyle Hidden -WorkingDirectory $dir -PassThru -ArgumentList @(
        '--bind','127.0.0.1','--port','14879','--save','""','--appendonly','no') -RedirectStandardOutput "$dir/redis.log"
    Start-Sleep -Milliseconds 800
    $info = & "$RedisBin/redis-cli.exe" -h 127.0.0.1 -p 14879 info server
    if ($redis.HasExited -or ($info -notcontains "process_id:$($redis.Id)")) {throw 'Isolated Redis did not start'}
    & $exe $Mode $Seconds @steps 2>&1 | Tee-Object -FilePath "$dir/driver.log"
    if($LASTEXITCODE -or $redis.HasExited){throw 'Path probe failed'}
    $rows=@(Get-Content -LiteralPath "$dir/driver.log"|Where-Object { $_.StartsWith('PATH ') }|ForEach-Object{$_.Substring(5)|ConvertFrom-Json})
    if($rows.Count -ne $steps.Count+1 -or ($rows|Where-Object {$_.rankEnabled -ne $false})) { throw 'Incomplete measurement or ranks enabled' }
    foreach($row in $rows){
        $ok = $row.offered -eq $row.received -and $row.upOffered -eq $row.upReceived -and
            !$row.orderErrors -and !$row.tcpDrops -and !$row.invalid -and !$row.rpcErrors -and !$row.drops -and !$row.pendingOrClosed -and
            $row.perSec -ge (0.99 * $row.offered / $row.seconds) -and $row.upPerSec -ge (0.99 * $row.upOffered / $row.seconds)
        $row | Add-Member -NotePropertyName complete -NotePropertyValue $ok
        $row | Add-Member -NotePropertyName withinFrame -NotePropertyValue ($ok -and $row.p99Ms -le 50 -and $row.upP99Ms -le 50)
    }
    $rows|Where-Object stage -gt 0|Export-Csv -Encoding utf8 "$dir/results.csv"
    $passed = @($rows|Where-Object { $_.stage -gt 0 -and $_.withinFrame }).Count
    Write-Output "COMPLETE mode=$Mode ranking=disabled stages=$($steps.Count) within50ms=$passed"
} finally {
    if($redis -and !$redis.HasExited){
        $redis.Kill()
        $redis.WaitForExit()
    }
}
