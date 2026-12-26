#requires -Version 5.1
<#
.SYNOPSIS
    Uninstalls VPrint Router: removes the virtual printer, port monitor, tray app,
    autostart entry, Start Menu shortcut and (unless -KeepData) queue/log folders.

.DESCRIPTION
    Must be run as Administrator (the script requests elevation automatically).
    The Windows Print Spooler is restarted while the monitor DLL is removed.
#>
[CmdletBinding()]
param(
    [switch]$KeepData
)

$ErrorActionPreference = 'Stop'

# ---- Elevation --------------------------------------------------------------
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = New-Object Security.Principal.WindowsPrincipal($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Write-Host 'Administrator rights are required. Requesting elevation (confirm the UAC prompt)...'
    $shellExe = (Get-Process -Id $PID).Path
    $argList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"")
    foreach ($entry in $PSBoundParameters.GetEnumerator()) {
        if ($entry.Value -is [switch]) {
            if ($entry.Value.IsPresent) { $argList += "-$($entry.Key)" }
        } else {
            $argList += "-$($entry.Key)"
            $argList += "`"$($entry.Value)`""
        }
    }
    try {
        $proc = Start-Process -FilePath $shellExe -ArgumentList $argList -Verb RunAs -Wait -PassThru
        Write-Host "Elevated uninstaller finished with exit code $($proc.ExitCode)."
        exit $proc.ExitCode
    } catch {
        Write-Error "Elevation was cancelled or failed: $($_.Exception.Message)"
        exit 1
    }
}

function Write-Step([string]$text) {
    Write-Host "==> $text" -ForegroundColor Cyan
}

$portName = 'VPRINTER:'
$monitorKey = 'HKLM:\SYSTEM\CurrentControlSet\Control\Print\Monitors\VPrint Router Monitor'
$monitorDllName = 'VPrintMon.dll'
$system32Dll = Join-Path $env:WINDIR "System32\$monitorDllName"
$driverName = 'VPrint Router virtual printer driver'
$driverKey = "HKLM:\SYSTEM\CurrentControlSet\Control\Print\Environments\Windows x64\Drivers\Version-3\$driverName"
$spoolDriversDir = Join-Path $env:WINDIR 'System32\spool\DRIVERS\x64\3'
$settingsKey = 'HKLM:\SOFTWARE\VPrintRouter'
$runKey = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run'
$runValueName = 'VPrintRouter'
$dataRoot = Join-Path $env:ProgramData 'VPrintRouter'

# Remember settings before the registry key is deleted.
$installDir = Join-Path $env:ProgramFiles 'VPrintRouter'
if (Test-Path $settingsKey) {
    $settings = Get-ItemProperty -Path $settingsKey -ErrorAction SilentlyContinue
    if ($settings.InstallDir) { $installDir = [string]$settings.InstallDir }
}

Write-Host 'VPrint Router uninstaller' -ForegroundColor Green

# ---- Stop the tray app ------------------------------------------------------
Write-Step 'Stopping VPrintRouter tray app'
Get-Process -Name VPrintRouter -ErrorAction SilentlyContinue | ForEach-Object {
    try { $_.Kill() } catch { }
    try { $_.WaitForExit(3000) | Out-Null } catch { }
}
Start-Sleep -Milliseconds 300

# ---- Remove printer queues bound to the monitor -----------------------------
Write-Step 'Removing virtual printer queues'
$spooler = Get-Service -Name Spooler
if ($spooler.Status -ne 'Running') {
    try {
        Start-Service -Name Spooler -ErrorAction Stop
        $spooler.WaitForStatus('Running', [TimeSpan]::FromSeconds(30))
    } catch {
        Write-Warning "Could not start Print Spooler: $($_.Exception.Message)"
    }
}
if ((Get-Service -Name Spooler).Status -eq 'Running') {
    $queues = @(Get-Printer -ErrorAction SilentlyContinue | Where-Object {
        $_.Name -eq 'Virtual Print Router' -or $_.PortName -eq $portName -or $_.DriverName -eq $driverName
    })
    foreach ($queue in $queues) {
        Write-Host "    Removing printer '$($queue.Name)'"
        try {
            Remove-Printer -Name $queue.Name -ErrorAction Stop
        } catch {
            Write-Warning "Remove-Printer '$($queue.Name)' failed: $($_.Exception.Message)"
        }
    }
}

# ---- Remove autostart and shortcut ------------------------------------------
Write-Step 'Removing autostart entry and Start Menu shortcut'
Remove-ItemProperty -Path $runKey -Name $runValueName -ErrorAction SilentlyContinue
$shortcutPath = Join-Path ([Environment]::GetFolderPath('CommonPrograms')) 'VPrint Router.lnk'
if (Test-Path $shortcutPath) {
    Remove-Item -Path $shortcutPath -Force -ErrorAction SilentlyContinue
}

# ---- Remove custom printer driver and port monitor (spooler must be stopped) -
Write-Step 'Removing VPrint Router printer driver and port monitor (restarting Print Spooler)'
try {
    $svc = Get-Service -Name Spooler
    if ($svc.Status -ne 'Stopped') {
        Stop-Service -Name Spooler -Force -ErrorAction Stop
    }
    $svc.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))

    try {
        if (Test-Path $driverKey) {
            Remove-Item -Path $driverKey -Recurse -Force -ErrorAction Stop
        }
        if (Test-Path $spoolDriversDir) {
            Get-ChildItem -Path $spoolDriversDir -Filter 'vprinter*' -File -ErrorAction SilentlyContinue | ForEach-Object {
                $file = $_
                $removed = $false
                $lastError = $null
                for ($attempt = 1; $attempt -le 40; $attempt++) {
                    try {
                        Remove-Item -LiteralPath $file.FullName -Force -ErrorAction Stop
                        $removed = $true
                        break
                    } catch {
                        $lastError = $_
                        if ($attempt -lt 40) { Start-Sleep -Milliseconds 250 }
                    }
                }
                if (-not $removed) {
                    $scheduled = $false
                    try {
                        if (-not ('VPrintPendingFileDelete' -as [type])) {
                            Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class VPrintPendingFileDelete {
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool MoveFileEx(string existingFileName, string newFileName, int flags);
    public static bool DeleteOnReboot(string path) { return MoveFileEx(path, null, 4); }
}
'@
                        }
                        $scheduled = [VPrintPendingFileDelete]::DeleteOnReboot($file.FullName)
                    } catch { }
                    if ($scheduled) {
                        Write-Warning "File '$($file.FullName)' is locked by another process and will be removed after the next Windows restart."
                    } else {
                        Write-Warning "Could not remove $($file.FullName): $($lastError.Exception.Message)"
                    }
                }
            }
        }
    } catch {
        Write-Warning "Could not remove the printer driver key or its files: $($_.Exception.Message)"
    }

    try {
        if (Test-Path $monitorKey) {
            Remove-Item -Path $monitorKey -Recurse -Force -ErrorAction Stop
        }
    } catch {
        Write-Warning "Could not remove the monitor registry key: $($_.Exception.Message)"
    }
    $removeError = $null
    for ($attempt = 1; $attempt -le 20; $attempt++) {
        try {
            if (Test-Path $system32Dll) {
                Remove-Item -Path $system32Dll -Force -ErrorAction Stop
            }
            $removeError = $null
            break
        } catch {
            $removeError = $_
            Start-Sleep -Milliseconds 250
        }
    }
    if ($removeError) {
        Write-Warning "Could not remove ${system32Dll}: $($removeError.Exception.Message)"
    }
} catch {
    Write-Warning "Could not stop Print Spooler to remove the port monitor: $($_.Exception.Message)"
} finally {
    if ((Get-Service -Name Spooler).Status -ne 'Running') {
        Start-Service -Name Spooler -ErrorAction SilentlyContinue
    }
    try { (Get-Service -Name Spooler).WaitForStatus('Running', [TimeSpan]::FromSeconds(30)) } catch { }
}

# ---- Remove registry settings ----------------------------------------------
if (Test-Path $settingsKey) {
    Remove-Item -Path $settingsKey -Recurse -Force -ErrorAction SilentlyContinue
}

# ---- Remove installed files (only the files we installed) -------------------
Write-Step "Removing application files from $installDir"
foreach ($name in 'VPrintRouter.exe', 'VPrintMon.dll', 'README.md') {
    $file = Join-Path $installDir $name
    if (Test-Path $file) {
        Remove-Item -Path $file -Force -ErrorAction SilentlyContinue
    }
}
if (Test-Path $installDir) {
    $remaining = @(Get-ChildItem -Path $installDir -Force -ErrorAction SilentlyContinue)
    if ($remaining.Count -eq 0) {
        Remove-Item -Path $installDir -Force -ErrorAction SilentlyContinue
    } else {
        Write-Host "    Directory $installDir is not empty; leaving it in place."
    }
}

# ---- Remove data and per-user settings --------------------------------------
if ($KeepData) {
    Write-Host "Keeping queue/log data in $dataRoot (and per-user settings)."
} else {
    Write-Step 'Removing queue data, logs and per-user settings'
    if (Test-Path $dataRoot) {
        Remove-Item -Path $dataRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
    foreach ($dir in (Join-Path $env:APPDATA 'VPrintRouter'), (Join-Path $env:LOCALAPPDATA 'VPrintRouter')) {
        if (Test-Path $dir) {
            Remove-Item -Path $dir -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}

Write-Host ''
Write-Host 'VPrint Router uninstalled.' -ForegroundColor Green
if (-not $KeepData) {
    Write-Host 'Note: the inbox "Microsoft Print to PDF" printer and Windows itself were not changed.'
}
