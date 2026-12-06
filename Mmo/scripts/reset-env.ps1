# Reset test environment to a clean baseline (ASCII only).
#
# What it does:
#   1) TRUNCATE all 13 tables of the `mmo` database
#   2) clear Mmo\.tmp\logs (test logs)
#
# Guard: without -Yes it only prints what would be removed.
#
# Usage:
#   .\reset-env.ps1            # dry run
#   .\reset-env.ps1 -Yes       # actually reset
#   .\reset-env.ps1 -Yes -SkipDb

param(
    [switch]$Yes,
    [switch]$SkipDb,
    [string]$Mysql = "C:\Program Files\MySQL\MySQL Server 8.0\bin\mysql.exe",
    [string]$Password = "123456"
)

$ErrorActionPreference = 'Continue'
$Root = Split-Path -Parent $PSScriptRoot

$Tables = @(
    'account', 'auction', 'data_version', 'friend', 'guild', 'guild_member',
    'item_instance', 'item_log', 'mail', 'player', 'player_equip',
    'player_snapshot', 'trade_log'
)

Write-Host "================ reset env ================"

# ---- 1) database ----
if (-not $SkipDb) {
    if (-not (Test-Path $Mysql)) {
        Write-Host "[db] mysql client not found: $Mysql"
    } else {
        $sql = "SET FOREIGN_KEY_CHECKS=0;`n"
        foreach ($t in $Tables) { $sql += "TRUNCATE TABLE $t;`n" }
        $sql += "SET FOREIGN_KEY_CHECKS=1;`n"

        if (-not $Yes) {
            Write-Host "[db] DRY RUN, would truncate: $($Tables -join ', ')"
        } else {
            $tmp = Join-Path $Root ".tmp\reset.sql"
            New-Item -ItemType Directory -Force -Path (Split-Path -Parent $tmp) | Out-Null
            Set-Content -Path $tmp -Value $sql -Encoding ascii
            $cmd = '"' + $Mysql + '" --host=127.0.0.1 --user=root --password=' + $Password + ' --database=mmo < "' + $tmp + '" 2>nul'
            cmd /c $cmd
            Write-Host "[db] truncated $($Tables.Count) tables (exit=$LASTEXITCODE)"
        }
    }
}

# ---- 2) logs ----
$logs = Join-Path $Root ".tmp\logs"
if (Test-Path $logs) {
    $n = (Get-ChildItem $logs -Recurse -File | Measure-Object).Count
    if ($Yes) { Remove-Item $logs -Recurse -Force; Write-Host "[logs] deleted $logs ($n files)" }
    else { Write-Host "[logs] DRY RUN, would delete $logs ($n files)" }
} else {
    Write-Host "[logs] no log dir"
}

Write-Host "================ done ================"
