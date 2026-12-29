<#
.SYNOPSIS
    一键执行单元测试并发布 TaskbarMonitor (win-x64 Release)。
.EXAMPLE
    .\scripts\publish.ps1
    .\scripts\publish.ps1 -SelfContained
#>
[CmdletBinding()]
param(
    [switch]$SelfContained,
    [switch]$SkipTests,
    [string]$OutputDir
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$slnPath = Join-Path $repoRoot "TaskbarMonitor.sln"
$projPath = Join-Path $repoRoot "src\TaskbarMonitor\TaskbarMonitor.csproj"

if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $repoRoot "publish"
}

if (-not $SkipTests) {
    Write-Host "[1/2] 运行单元测试..." -ForegroundColor Cyan
    dotnet test $slnPath -c Release --nologo
    if ($LASTEXITCODE -ne 0) {
        throw "单元测试失败，已中止发布。"
    }
}

$scFlag = if ($SelfContained) { "true" } else { "false" }
Write-Host "[2/2] 发布 Release (SelfContained=$scFlag) 到 $OutputDir ..." -ForegroundColor Cyan

if (Test-Path $OutputDir) {
    Remove-Item -Path $OutputDir -Recurse -Force
}

dotnet publish $projPath `
    -c Release `
    -r win-x64 `
    --self-contained $scFlag `
    -o $OutputDir `
    --nologo

if ($LASTEXITCODE -ne 0) {
    throw "发布失败。"
}

$totalBytes = (Get-ChildItem -Path $OutputDir -Recurse -File | Measure-Object -Property Length -Sum).Sum
$totalMb = [Math]::Round($totalBytes / 1MB, 2)
Write-Host "发布完成：$OutputDir\TaskbarMonitor.exe（目录总计 $totalMb MB）" -ForegroundColor Green
