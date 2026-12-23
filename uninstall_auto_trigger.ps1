$ErrorActionPreference = "SilentlyContinue"
$isAdmin = ([Security.Principal.WindowsPrincipal] [Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    Start-Process powershell.exe -ArgumentList "-NoProfile -ExecutionPolicy Bypass -File `"$PSCommandPath`"" -Verb RunAs
    exit
}

Write-Host "正在删除计划任务 ArknightsAutoMute_OnGameStart..."
& schtasks.exe /Delete /TN "ArknightsAutoMute_OnGameStart" /F
Write-Host "正在关闭进程创建事件审计..."
& auditpol.exe /set /subcategory:"{0CCE922B-69AE-11D9-BED3-505054503030}" /success:disable | Out-Null
Write-Host "已取消随游戏自动启停。" -ForegroundColor Green
Read-Host "按回车键关闭窗口"
