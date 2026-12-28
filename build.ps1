#requires -Version 5.1
<#
.SYNOPSIS
    Builds VPrint Router: the native port monitor (VPrintMon.dll) and the
    self-contained tray application (VPrintRouter.exe).

.DESCRIPTION
    Output files are placed in .\dist:
      VPrintMon.dll        - x64 user-mode print port monitor (needs VS 2022 C++ tools)
      VPrintRouter.exe     - self-contained single-file .NET 8 WPF application
      VPrintRouterSetup.exe - GUI installer (built with -Setup after the first two files)

    Requires Visual Studio 2022 (or Build Tools) with the "Desktop development
    with C++" workload and the .NET 8 SDK (or a newer SDK able to target net8.0).
#>
[CmdletBinding()]
param(
    [ValidateSet('Release', 'Debug')]
    [string]$Configuration = 'Release',
    [switch]$SkipNative,
    [switch]$SkipApp,
    [switch]$Setup
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$dist = Join-Path $root 'dist'
$buildRoot = Join-Path $root 'build'
$objDir = Join-Path $buildRoot 'obj'
$publishDir = Join-Path $buildRoot 'publish'

New-Item -ItemType Directory -Force $dist, $objDir | Out-Null

function Invoke-NativeBuild {
    $src = Join-Path $root 'src\VPrintMon\VPrintMon.cpp'
    $def = Join-Path $root 'src\VPrintMon\VPrintMon.def'
    $outDll = Join-Path $dist 'VPrintMon.dll'

    $vcvars = $env:VPRINT_VCVARS
    if (-not $vcvars) {
        $vsPath = $null
        $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
        if (Test-Path $vswhere) {
            $vsPath = & $vswhere -latest -products * `
                -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 `
                -property installationPath | Select-Object -First 1
        }
        if (-not $vsPath) {
            foreach ($edition in 'Enterprise', 'Professional', 'Community', 'BuildTools') {
                $candidate = Join-Path $env:ProgramFiles "Microsoft Visual Studio\2022\$edition"
                if (Test-Path (Join-Path $candidate 'VC\Auxiliary\Build\vcvars64.bat')) {
                    $vsPath = $candidate
                    break
                }
            }
        }
        if (-not $vsPath) {
            throw 'Visual Studio 2022 with the C++ x64 build tools was not found. Install "Desktop development with C++" or set VPRINT_VCVARS to vcvars64.bat.'
        }
        $vcvars = Join-Path $vsPath 'VC\Auxiliary\Build\vcvars64.bat'
    }
    if (-not (Test-Path $vcvars)) {
        throw "vcvars64.bat was not found: $vcvars"
    }

    Write-Host "Building port monitor ($Configuration, x64)..."
    if (Test-Path $outDll) { Remove-Item $outDll -Force }
    $cmdFile = Join-Path $objDir 'build_monitor.cmd'
    $optFlag = if ($Configuration -eq 'Debug') { '/Od /Zi' } else { '/O2' }
    $cl = "cl /nologo $optFlag /MT /W4 /EHsc /std:c++17 /DUNICODE /D_UNICODE /DWIN32_LEAN_AND_MEAN /D_WIN32_WINNT=0x0A00 /LD `"$src`" /Fo:`"$objDir\VPrintMon.obj`" /Fe:`"$outDll`" /link /DEF:`"$def`" /IMPLIB:`"$objDir\VPrintMon.lib`" /SUBSYSTEM:WINDOWS advapi32.lib winspool.lib"
    $lines = @(
        '@echo off',
        "call `"$vcvars`" >nul",
        'if errorlevel 1 exit /b 1',
        $cl
    )
    Set-Content -Path $cmdFile -Value $lines -Encoding ASCII
    & cmd.exe /d /c "`"$cmdFile`""
    if ($LASTEXITCODE -ne 0) {
        throw "Native port monitor build failed with exit code $LASTEXITCODE."
    }
    if (-not (Test-Path $outDll)) {
        throw 'VPrintMon.dll was not produced.'
    }
    Remove-Item (Join-Path $dist 'VPrintMon.lib'), (Join-Path $dist 'VPrintMon.exp') -Force -ErrorAction SilentlyContinue
}

function Invoke-AppBuild {
    $csproj = Join-Path $root 'src\VPrintRouter\VPrintRouter.csproj'
    Write-Host "Publishing VPrintRouter.exe ($Configuration, win-x64, self-contained)..."
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
        throw 'dotnet SDK was not found in PATH.'
    }
    if (Test-Path $publishDir) {
        Remove-Item $publishDir -Recurse -Force
    }
    & dotnet publish $csproj -c $Configuration -r win-x64 --self-contained true -o $publishDir `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:DebugSymbols=false
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed with exit code $LASTEXITCODE."
    }

    $exe = Join-Path $publishDir 'VPrintRouter.exe'
    if (-not (Test-Path $exe)) {
        throw 'VPrintRouter.exe was not produced.'
    }
    Copy-Item $exe (Join-Path $dist 'VPrintRouter.exe') -Force
}

if (-not $SkipNative) { Invoke-NativeBuild }
if (-not $SkipApp) { Invoke-AppBuild }
if ($Setup) {
    Write-Host ''
    Write-Host 'Building VPrintRouterSetup.exe...'
    & (Join-Path $root 'build-setup.ps1') -Configuration $Configuration
}

Write-Host ''
Write-Host 'Build artifacts:'
Get-ChildItem $dist -File | Select-Object Name, @{ Name = 'SizeMB'; Expression = { '{0:0.00}' -f ($_.Length / 1MB) } }, LastWriteTime | Format-Table -AutoSize
