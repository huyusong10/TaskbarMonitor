@echo off
setlocal EnableExtensions

set "NO_PAUSE=0"
if /I "%~1"=="--nopause" set "NO_PAUSE=1"

echo ==================================================
echo   TaskbarMonitor Dependency Installer (x64)
echo ==================================================
echo Targets:
echo   1. PawnIO signed driver (CPU temperature and power)
echo   2. .NET 10 Desktop Runtime (x64)
echo.

REM Self-elevate if not running as Administrator (required to install kernel driver)
net session >nul 2>&1
if errorlevel 1 (
    echo Requesting Administrator privileges via UAC...
    set "TM_SELF=%~f0"
    set "TM_ARGS=%*"
    if "%~1"=="" (
        powershell -NoProfile -ExecutionPolicy Bypass -Command "Start-Process -FilePath $env:TM_SELF -Verb RunAs"
    ) else (
        powershell -NoProfile -ExecutionPolicy Bypass -Command "Start-Process -FilePath $env:TM_SELF -ArgumentList $env:TM_ARGS -Verb RunAs"
    )
    if errorlevel 1 (
        echo [ERROR] Administrator elevation was cancelled or failed.
        if "%NO_PAUSE%"=="0" pause
        exit /b 1
    )
    exit /b 0
)

set "HAS_ERROR=0"
set "REBOOT_REQUIRED=0"

echo [1/2] Checking PawnIO driver...
sc.exe query PawnIO >nul 2>&1
if not errorlevel 1 (
    echo [OK] PawnIO driver is already installed.
    goto :check_dotnet
)

if exist "%~dp0PawnIO_setup.exe" (
    echo Installing PawnIO from local offline package...
    "%~dp0PawnIO_setup.exe" -install -silent
    if errorlevel 3010 (
        if not errorlevel 3011 set "REBOOT_REQUIRED=1"
    )
    goto :verify_pawnio
)

where winget >nul 2>&1
if not errorlevel 1 (
    echo Installing PawnIO via winget...
    winget install -e --id namazso.PawnIO --source winget --accept-source-agreements --accept-package-agreements
    sc.exe query PawnIO >nul 2>&1
    if not errorlevel 1 goto :verify_pawnio
    echo [WARN] winget install did not complete, trying official installer download...
)

echo Downloading official PawnIO_setup.exe and verifying Authenticode signature...
powershell -NoProfile -ExecutionPolicy Bypass -Command "$ErrorActionPreference='Stop'; [Net.ServicePointManager]::SecurityProtocol=[Net.SecurityProtocolType]::Tls12; $dir=Join-Path $env:SystemRoot 'Temp\TaskbarMonitor_PawnIO'; New-Item -ItemType Directory -Path $dir -Force | Out-Null; $dst=Join-Path $dir 'PawnIO_setup.exe'; try { Invoke-WebRequest -UseBasicParsing -Uri 'https://github.com/namazso/PawnIO.Setup/releases/latest/download/PawnIO_setup.exe' -OutFile $dst; $sig=Get-AuthenticodeSignature -FilePath $dst; if ($sig.Status -ne 'Valid') { throw ('Invalid signature: ' + $sig.Status) }; $p=Start-Process -FilePath $dst -ArgumentList '-install','-silent' -Wait -PassThru; exit $p.ExitCode } finally { Remove-Item -Path $dir -Recurse -Force -ErrorAction SilentlyContinue }"
set "DL_RC=%ERRORLEVEL%"
if "%DL_RC%"=="3010" set "REBOOT_REQUIRED=1"

:verify_pawnio
sc.exe query PawnIO >nul 2>&1
if not errorlevel 1 (
    echo [OK] PawnIO driver installed successfully.
) else (
    echo [ERROR] PawnIO driver installation failed.
    echo         Manual download: https://pawnio.eu/
    set "HAS_ERROR=1"
)

:check_dotnet
echo.
echo [2/2] Checking .NET 10 Desktop Runtime (x64)...
dir /b "%ProgramFiles%\dotnet\shared\Microsoft.WindowsDesktop.App\10.*" >nul 2>&1
if not errorlevel 1 (
    echo [OK] .NET 10 Desktop Runtime x64 is already installed.
    goto :summary
)

where winget >nul 2>&1
if not errorlevel 1 (
    echo Installing .NET 10 Desktop Runtime x64 via winget...
    winget install -e --id Microsoft.DotNet.DesktopRuntime.10 --source winget --accept-source-agreements --accept-package-agreements
) else (
    echo [WARN] winget is not available on this system.
)

dir /b "%ProgramFiles%\dotnet\shared\Microsoft.WindowsDesktop.App\10.*" >nul 2>&1
if not errorlevel 1 (
    echo [OK] .NET 10 Desktop Runtime x64 installed successfully.
) else (
    echo [ERROR] .NET 10 Desktop Runtime x64 installation failed.
    echo         Manual download: https://dotnet.microsoft.com/download/dotnet/10.0
    set "HAS_ERROR=1"
)

:summary
echo.
if "%HAS_ERROR%"=="0" (
    if "%REBOOT_REQUIRED%"=="1" (
        echo [DONE] All dependencies installed. A Windows reboot is recommended before starting TaskbarMonitor.exe.
    ) else (
        echo [DONE] All dependencies are ready. You can now run TaskbarMonitor.exe.
    )
) else (
    echo [FAIL] One or more dependencies could not be installed. Check the errors above.
)

if "%NO_PAUSE%"=="0" pause
exit /b %HAS_ERROR%
