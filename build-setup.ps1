#requires -Version 5.1
<#
.SYNOPSIS
    Builds the VPrint Router setup executable: dist\VPrintRouterSetup.exe.

.DESCRIPTION
    Packs dist\VPrintRouter.exe, dist\VPrintMon.dll, docs\USER_GUIDE.md (installed
    as README.md) and the custom printer driver profile (driver\vprinter.gpd,
    driver\vprinter-pipelineconfig.xml) into payload.zip, embeds the archive into
    the self-contained WinForms installer (src\VPrintRouterSetup) and publishes it
    as a single x64 executable.

    Run .\build.ps1 first (or .\build.ps1 -Setup) so that dist\VPrintRouter.exe
    and dist\VPrintMon.dll are up to date.
#>
[CmdletBinding()]
param(
    [ValidateSet('Release', 'Debug')]
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$dist = Join-Path $root 'dist'
$setupBuild = Join-Path $root 'build\setup'
$payloadDir = Join-Path $setupBuild 'payload'
$payloadZip = Join-Path $setupBuild 'payload.zip'
$publishDir = Join-Path $setupBuild 'publish'
$csproj = Join-Path $root 'src\VPrintRouterSetup\VPrintRouterSetup.csproj'

$payloadFiles = @(
    @{ Source = (Join-Path $dist 'VPrintRouter.exe'); Name = 'VPrintRouter.exe' },
    @{ Source = (Join-Path $dist 'VPrintMon.dll'); Name = 'VPrintMon.dll' },
    @{ Source = (Join-Path $root 'docs\USER_GUIDE.md'); Name = 'README.md' },
    @{ Source = (Join-Path $root 'driver\vprinter.gpd'); Name = 'vprinter.gpd' },
    @{ Source = (Join-Path $root 'driver\vprinter-pipelineconfig.xml'); Name = 'vprinter-pipelineconfig.xml' }
)

foreach ($item in $payloadFiles) {
    if (-not (Test-Path -LiteralPath $item.Source)) {
        throw "Missing $($item.Source). Run .\build.ps1 first."
    }
}

Write-Host 'Preparing installer payload...'
if (Test-Path -LiteralPath $payloadDir) { Remove-Item -LiteralPath $payloadDir -Recurse -Force }
if (Test-Path -LiteralPath $payloadZip) { Remove-Item -LiteralPath $payloadZip -Force }
New-Item -ItemType Directory -Force $payloadDir, $setupBuild | Out-Null
foreach ($item in $payloadFiles) {
    Copy-Item -LiteralPath $item.Source -Destination (Join-Path $payloadDir $item.Name) -Force
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory(
    $payloadDir,
    $payloadZip,
    [System.IO.Compression.CompressionLevel]::Optimal,
    $false)
if (-not (Test-Path -LiteralPath $payloadZip)) {
    throw 'payload.zip was not created.'
}
Write-Host ("  payload.zip: {0:0.00} MB" -f ((Get-Item -LiteralPath $payloadZip).Length / 1MB))

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw 'dotnet SDK was not found in PATH.'
}

Write-Host "Publishing VPrintRouterSetup.exe ($Configuration, win-x64, self-contained)..."
if (Test-Path -LiteralPath $publishDir) { Remove-Item -LiteralPath $publishDir -Recurse -Force }

& dotnet publish $csproj -c $Configuration -r win-x64 --self-contained true -o $publishDir `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:DebugSymbols=false `
    "-p:PayloadZip=$payloadZip"
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish of the setup failed with exit code $LASTEXITCODE."
}

$setupExe = Join-Path $publishDir 'VPrintRouterSetup.exe'
if (-not (Test-Path -LiteralPath $setupExe)) {
    throw 'VPrintRouterSetup.exe was not produced.'
}
New-Item -ItemType Directory -Force $dist | Out-Null
$distExe = Join-Path $dist 'VPrintRouterSetup.exe'
Copy-Item -LiteralPath $setupExe -Destination $distExe -Force

$hash = (Get-FileHash -LiteralPath $distExe -Algorithm SHA256).Hash
Write-Host ''
Write-Host 'Installer artifact:'
Get-Item -LiteralPath $distExe |
    Select-Object Name, @{ Name = 'SizeMB'; Expression = { '{0:0.00}' -f ($_.Length / 1MB) } }, LastWriteTime |
    Format-Table -AutoSize
Write-Host "SHA-256: $hash"
