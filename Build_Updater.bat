@echo off
cd /d "%~dp0"
chcp 65001 >nul

set "CSC=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=C:\Windows\Microsoft.NET\Framework\v4.0.30319\csc.exe"

if not exist "%CSC%" (
    echo [ERROR] Built-in .NET Framework csc.exe was not found.
    pause
    exit /b 1
)

"%CSC%" /nologo /optimize+ /codepage:65001 /target:exe /out:CarbonPluginUpdater.exe /r:Microsoft.VisualBasic.dll CarbonPluginUpdater.cs

if %ERRORLEVEL% equ 0 (
    echo [OK] Built standalone executable: CarbonPluginUpdater.exe
) else (
    echo [ERROR] Compilation failed. Make sure CarbonPluginUpdater.cs is saved as UTF-8.
)
pause