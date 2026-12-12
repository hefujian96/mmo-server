# 跑一轮压测并绑定 CPU 亲和性（Bot 用 8-11 逻辑核，服务端留 0-7）。
# 用法: powershell -File scripts/stress-run.ps1 -Count 400 -Seconds 60 -Ramp 50 -Prefix p1 -Chat 0 -Mix 0
param(
    [int]$Count = 200,
    [int]$Seconds = 60,
    [int]$Ramp = 50,
    [string]$Prefix = "s",
    [int]$Chat = 0,
    [int]$Mix = 0,
    [string]$Tag = "run"
)

$ErrorActionPreference = "Continue"

$root = Split-Path -Parent $PSScriptRoot
$dir = Join-Path $root ".tmp\stress\$Tag"
New-Item -ItemType Directory -Force -Path $dir | Out-Null

$env:DOTNET_ROLL_FORWARD = "LatestMajor"
$env:MMO_STRESS_COMBAT = "100"

if ($Chat -gt 0) { $env:MMO_STRESS_CHAT = "$Chat" } else { Remove-Item Env:MMO_STRESS_CHAT -ErrorAction SilentlyContinue }
if ($Mix -gt 0) { $env:MMO_STRESS_MIX = "$Mix" } else { Remove-Item Env:MMO_STRESS_MIX -ErrorAction SilentlyContinue }

$exe = Join-Path $root "tools\Stress\bin\Debug\net8.0\Mmo.Stress.exe"
$out = Join-Path $dir "bot-$Prefix.log"
$err = Join-Path $dir "bot-$Prefix.err.log"

$proc = Start-Process -FilePath $exe -ArgumentList @("8080", "$Count", "$Seconds", "$Ramp", "$Prefix") `
    -NoNewWindow -PassThru -RedirectStandardOutput $out -RedirectStandardError $err

# Bot 绑 8-11（掩码 0x0F00）；服务端由外部脚本绑 0-7（掩码 0x00FF）
try { $proc.ProcessorAffinity = [IntPtr]0x0F00 } catch { }

$proc.WaitForExit()

Get-Content $out -Encoding UTF8 | Select-String -Pattern "SUMMARY" | ForEach-Object { $_.Line }
if (Test-Path $err) {
    $e = Get-Content $err -Encoding UTF8 | Select-Object -First 3
    if ($e) { Write-Host "[stderr] $($e -join ' | ')" }
}
