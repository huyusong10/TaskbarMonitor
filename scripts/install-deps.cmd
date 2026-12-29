@echo off
chcp 65001 >nul
echo ============================================
echo   TaskbarMonitor 运行依赖一键安装工具
echo ============================================
echo 将使用 winget 安装：
echo   1. PawnIO 签名驱动（用于读取 CPU 温度与功耗）
echo   2. .NET 10 Desktop Runtime x64（如果尚未安装）
echo.
pause

echo [1/2] 安装 PawnIO 驱动...
winget install -e --id namazso.PawnIO --source winget --accept-source-agreements --accept-package-agreements

echo.
echo [2/2] 安装 .NET 10 Desktop Runtime (x64)...
winget install -e --id Microsoft.DotNet.DesktopRuntime.10 --source winget --accept-source-agreements --accept-package-agreements

echo.
echo 安装完成，现在可以直接双击 TaskbarMonitor.exe 运行。
pause
