@echo off
chcp 65001 >nul
set CSC=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" (
    echo 未找到 .NET Framework 4.x 编译器: %CSC%
    pause
    exit /b 1
)
"%CSC%" /nologo /target:winexe /optimize+ /out:"%~dp0ArknightsAutoMute.exe" /r:System.Windows.Forms.dll /r:System.Drawing.dll "%~dp0Program.cs"
if %errorlevel% neq 0 (
    echo 编译失败！
    pause
    exit /b 1
)
echo 编译成功: %~dp0ArknightsAutoMute.exe
