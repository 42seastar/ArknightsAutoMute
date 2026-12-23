$ErrorActionPreference = "Stop"

# 检查管理员权限，如果没有则自动请求 UAC 提权
$isAdmin = ([Security.Principal.WindowsPrincipal] [Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    Start-Process powershell.exe -ArgumentList "-NoProfile -ExecutionPolicy Bypass -File `"$PSCommandPath`"" -Verb RunAs
    exit
}

function Find-ArknightsExecutable {
    # 1. 如果游戏正在运行，直接获取进程路径
    $running = Get-Process -Name "Arknights" -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($running) {
        try {
            if ($running.Path -and (Test-Path $running.Path)) {
                return $running.Path
            }
        } catch {}
    }

    # 2. 通过开始菜单和桌面的鹰角启动器 / 明日方舟快捷方式自动定位
    $shortcutDirs = @(
        "$env:APPDATA\Microsoft\Windows\Start Menu\Programs",
        "$env:ProgramData\Microsoft\Windows\Start Menu\Programs",
        "$env:USERPROFILE\Desktop",
        "$env:PUBLIC\Desktop"
    )
    $wsh = New-Object -ComObject WScript.Shell
    foreach ($dir in $shortcutDirs) {
        if (-not (Test-Path $dir)) { continue }
        $links = Get-ChildItem -Path $dir -Filter "*.lnk" -Recurse -ErrorAction SilentlyContinue |
            Where-Object { $_.Name -match "鹰角|Hypergryph|明日方舟|Arknights" }
        foreach ($lnk in $links) {
            try {
                $target = $wsh.CreateShortcut($lnk.FullName).TargetPath
                if (-not $target) { continue }
                if ((Split-Path $target -Leaf) -ieq "Arknights.exe" -and (Test-Path $target)) {
                    return $target
                }
                $parent = Split-Path $target -Parent
                if ($parent -and (Test-Path $parent)) {
                    $found = Get-ChildItem -Path $parent -Filter "Arknights.exe" -Recurse -Depth 4 -ErrorAction SilentlyContinue | Select-Object -First 1
                    if ($found) { return $found.FullName }
                }
            } catch {}
        }
    }

    # 3. 检查常见默认安装路径
    $commonPaths = @(
        "C:\Program Files\Hypergryph Launcher\games\Arknights\Arknights.exe",
        "C:\Program Files (x86)\Hypergryph Launcher\games\Arknights\Arknights.exe",
        "D:\Hypergryph Launcher\games\Arknights\Arknights.exe",
        "E:\Hypergryph Launcher\games\Arknights\Arknights.exe"
    )
    foreach ($p in $commonPaths) {
        if (Test-Path $p) { return $p }
    }

    return $null
}

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$toolExe = Join-Path $scriptDir "ArknightsAutoMute.exe"
$taskName = "ArknightsAutoMute_OnGameStart"
$currentUser = "$env:USERDOMAIN\$env:USERNAME"

if (-not (Test-Path $toolExe)) {
    Write-Host "未找到 ArknightsAutoMute.exe，请先运行 build.bat 编译或将脚本放在 exe 同目录下。" -ForegroundColor Red
    Read-Host "按回车键关闭窗口"
    exit 1
}

Write-Host "=== 明日方舟后台静音 - 随游戏自动启停配置 ===" -ForegroundColor Cyan
Write-Host ""

$gameExe = Find-ArknightsExecutable
if ($gameExe) {
    Write-Host "已自动找到明日方舟 PC 端路径：" -ForegroundColor Green
    Write-Host "  $gameExe"
    Write-Host ""
    $confirm = Read-Host "是否使用该路径？直接按回车确认，输入 n 手动选择"
    if ($confirm -match "^[nN]") {
        $gameExe = $null
    }
}

if (-not $gameExe) {
    Write-Host "请在弹出的窗口中选择 Arknights.exe（通常位于 鹰角启动器安装目录\games\Arknights\Arknights.exe）..." -ForegroundColor Yellow
    Add-Type -AssemblyName System.Windows.Forms
    $dialog = New-Object System.Windows.Forms.OpenFileDialog
    $dialog.Title = "请选择明日方舟 PC 端主程序 (Arknights.exe)"
    $dialog.Filter = "明日方舟主程序 (Arknights.exe)|Arknights.exe|所有可执行文件 (*.exe)|*.exe"
    if ($dialog.ShowDialog() -eq [System.Windows.Forms.DialogResult]::OK) {
        $gameExe = $dialog.FileName
    }
}

if (-not $gameExe -or -not (Test-Path $gameExe)) {
    Write-Host "未选择有效的 Arknights.exe，配置已取消。" -ForegroundColor Red
    Read-Host "按回车键关闭窗口"
    exit 1
}

Write-Host ""
Write-Host "目标游戏: $gameExe"
Write-Host "静音工具: $toolExe"
Write-Host "当前用户: $currentUser"
Write-Host ""

# 1. 开启 Windows 进程创建事件审计 (Event ID 4688)，使用语言无关的 GUID
Write-Host "[1/4] 开启 Windows 进程创建事件监听..."
& auditpol.exe /set /subcategory:"{0CCE922B-69AE-11D9-BED3-505054503030}" /success:enable | Out-Null
if ($LASTEXITCODE -ne 0) {
    throw "开启进程创建审计失败 (auditpol 退出码: $LASTEXITCODE)"
}

# 2. 创建事件触发型计划任务（精确匹配游戏路径，绝不触发模拟器等其他程序）
Write-Host "[2/4] 注册 Windows 事件触发计划任务..."
$escapedGameExe = [System.Security.SecurityElement]::Escape($gameExe)
$escapedToolExe = [System.Security.SecurityElement]::Escape($toolExe)
$escapedWorkDir = [System.Security.SecurityElement]::Escape($scriptDir)
$escapedUser = [System.Security.SecurityElement]::Escape($currentUser)

$xmlContent = @"
<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <RegistrationInfo>
    <Description>当明日方舟 PC 端 (Arknights.exe) 启动时自动运行后台静音工具，游戏关闭后自动退出。</Description>
  </RegistrationInfo>
  <Triggers>
    <EventTrigger>
      <Enabled>true</Enabled>
      <Subscription>&lt;QueryList&gt;&lt;Query Id="0" Path="Security"&gt;&lt;Select Path="Security"&gt;*[System[Provider[@Name='Microsoft-Windows-Security-Auditing'] and EventID=4688]] and *[EventData[Data[@Name='NewProcessName'] and (Data='$escapedGameExe')]]&lt;/Select&gt;&lt;/Query&gt;&lt;/QueryList&gt;</Subscription>
    </EventTrigger>
  </Triggers>
  <Principals>
    <Principal id="Author">
      <UserId>$escapedUser</UserId>
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>LeastPrivilege</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>true</AllowHardTerminate>
    <StartWhenAvailable>false</StartWhenAvailable>
    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
    <IdleSettings>
      <StopOnIdleEnd>false</StopOnIdleEnd>
      <RestartOnIdle>false</RestartOnIdle>
    </IdleSettings>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <Hidden>false</Hidden>
    <RunOnlyIfIdle>false</RunOnlyIfIdle>
    <WakeToRun>false</WakeToRun>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Priority>7</Priority>
  </Settings>
  <Actions Context="Author">
    <Exec>
      <Command>"$escapedToolExe"</Command>
      <Arguments>--auto-exit --silent</Arguments>
      <WorkingDirectory>$escapedWorkDir</WorkingDirectory>
    </Exec>
  </Actions>
</Task>
"@

$tempXml = Join-Path $env:TEMP "ArknightsAutoMute_Task.xml"
[System.IO.File]::WriteAllText($tempXml, $xmlContent, [System.Text.Encoding]::Unicode)
try {
    & schtasks.exe /Create /TN $taskName /XML $tempXml /F
    if ($LASTEXITCODE -ne 0) {
        throw "创建计划任务失败 (schtasks 退出码: $LASTEXITCODE)"
    }
}
finally {
    Remove-Item $tempXml -ErrorAction SilentlyContinue
}

# 3. 取消旧的开机自启注册表项，做到平时完全不常驻
Write-Host "[3/4] 移除开机自启项（改为随游戏按需启动）..."
Remove-ItemProperty -Path "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run" -Name "ArknightsAutoMute" -ErrorAction SilentlyContinue

# 4. 结束当前常驻的静音工具进程（如果明日方舟没在运行）
Write-Host "[4/4] 清理当前常驻进程..."
$gameRunning = Get-Process -Name "Arknights" -ErrorAction SilentlyContinue
if (-not $gameRunning) {
    Get-Process -Name "ArknightsAutoMute" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
}

Write-Host ""
Write-Host "配置完成！" -ForegroundColor Green
Write-Host "效果：平时后台零进程；启动明日方舟 PC 端时自动启动静音工具，关闭明日方舟后自动退出。"
Write-Host "提示：如果以后移动了本工具或游戏的安装目录，重新运行本脚本即可。"
Write-Host ""
Read-Host "按回车键关闭窗口"
