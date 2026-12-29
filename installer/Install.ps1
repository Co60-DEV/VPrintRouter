#requires -Version 5.1
<#
.SYNOPSIS
    Installs VPrint Router: the virtual printer, its port monitor and the tray app.

.DESCRIPTION
    Must be run as Administrator (the script requests elevation automatically).
    Installation restarts the Windows Print Spooler, so active print jobs of
    other printers may be interrupted.

    What it does:
      1. Stops a running VPrintRouter tray app and removes an older VPrint Router
         printer / print queue bound to the VPRINTER: port.
      2. Copies VPrintRouter.exe and VPrintMon.dll to the install directory.
      3. Creates C:\ProgramData\VPrintRouter\Queue and \logs and grants Modify
         permission to the built-in Users group (the port monitor runs as SYSTEM).
      4. Installs the custom "VPrint Router virtual printer driver" (a clone of the
         inbox v3 XPS driver "Microsoft enhanced Point and Print compatibility driver"
         with driver\vprinter.gpd and driver\vprinter-pipelineconfig.xml) into the x64
         spool driver folder.  Inbox driver files are not modified.
      5. Stops the spooler, installs VPrintMon.dll into System32, registers the
         "VPrint Router Monitor" monitor and the "VPRINTER:" port, starts the spooler.
      6. Creates the "Virtual Print Router" queue on the VPRINTER: port using the
         custom driver, so paper sizes, orientation and duplex are exposed in the
         Windows printing UI.  Windows blocks v4 class drivers such as "Microsoft
         Print To PDF" from being used with third-party port monitors.
      7. Registers the app in the machine Run key and starts it in the interactive
         desktop (non-elevated).

    Uninstall with .\installer\Uninstall.ps1.
#>
[CmdletBinding()]
param(
    [string]$InstallDir = (Join-Path $env:ProgramFiles 'VPrintRouter'),
    [string]$PrinterName = 'Virtual Print Router',
    [switch]$NoAutostart,
    [switch]$NoLaunch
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
        Write-Host "Elevated installer finished with exit code $($proc.ExitCode)."
        exit $proc.ExitCode
    } catch {
        Write-Error "Elevation was cancelled or failed: $($_.Exception.Message)"
        exit 1
    }
}

# ---- Paths and constants ----------------------------------------------------
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot = Split-Path -Parent $scriptDir
$distDir = Join-Path $repoRoot 'dist'
$sourceExe = Join-Path $distDir 'VPrintRouter.exe'
$sourceDll = Join-Path $distDir 'VPrintMon.dll'
$sourceGpd = Join-Path $repoRoot 'driver\vprinter.gpd'
$sourcePipeline = Join-Path $repoRoot 'driver\vprinter-pipelineconfig.xml'

$portName = 'VPRINTER:'
$monitorKeyName = 'VPrint Router Monitor'
$monitorDllName = 'VPrintMon.dll'
$monitorKey = "HKLM:\SYSTEM\CurrentControlSet\Control\Print\Monitors\$monitorKeyName"
$monitorPortsKey = Join-Path $monitorKey 'Ports'
$system32Dll = Join-Path $env:WINDIR "System32\$monitorDllName"
$dataRoot = Join-Path $env:ProgramData 'VPrintRouter'
$queueDir = Join-Path $dataRoot 'Queue'
$logDir = Join-Path $dataRoot 'logs'
$settingsKey = 'HKLM:\SOFTWARE\VPrintRouter'
$runKey = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run'
$runValueName = 'VPrintRouter'
$commonPrograms = [Environment]::GetFolderPath('CommonPrograms')
$shortcutPath = Join-Path $commonPrograms 'VPrint Router.lnk'
$baseDriverName = 'Microsoft enhanced Point and Print compatibility driver'
$driverName = 'VPrint Router virtual printer driver'
$driverGpdName = 'vprinter.gpd'
$pipelineConfigName = 'vprinter-pipelineconfig.xml'
$driversKey = 'HKLM:\SYSTEM\CurrentControlSet\Control\Print\Environments\Windows x64\Drivers\Version-3'
$driverKey = Join-Path $driversKey $driverName
$baseDriverKey = Join-Path $driversKey $baseDriverName
$spoolDriversDir = Join-Path $env:WINDIR 'System32\spool\DRIVERS\x64\3'
$installedExe = Join-Path $InstallDir 'VPrintRouter.exe'

function Write-Step([string]$text) {
    Write-Host "==> $text" -ForegroundColor Cyan
}

Write-Host 'VPrint Router installer' -ForegroundColor Green

# ---- Preflight --------------------------------------------------------------
if (-not (Test-Path $sourceExe)) { throw "Missing $sourceExe. Run .\build.ps1 first." }
if (-not (Test-Path $sourceDll)) { throw "Missing $sourceDll. Run .\build.ps1 first." }
if (-not (Test-Path $sourceGpd)) { throw "Missing $sourceGpd." }
if (-not (Test-Path $sourcePipeline)) { throw "Missing $sourcePipeline." }

$driver = Get-PrinterDriver -ErrorAction SilentlyContinue | Where-Object { $_.Name -eq $baseDriverName } | Select-Object -First 1
if (-not $driver) {
    throw "The inbox print driver '$baseDriverName' was not found. It is installed with standard Windows printing components (prnms003.inf); restore Windows printing components and run the installer again."
}

$spooler = Get-Service -Name Spooler
if ($spooler.Status -ne 'Running') {
    Start-Service -Name Spooler
    $spooler.WaitForStatus('Running', [TimeSpan]::FromSeconds(30))
}

# ---- Stop the tray app and clean up an older queue --------------------------
Write-Step 'Stopping VPrintRouter tray app (if running)'
Get-Process -Name VPrintRouter -ErrorAction SilentlyContinue | ForEach-Object {
    try { $_.Kill() } catch { }
    try { $_.WaitForExit(3000) | Out-Null } catch { }
}
Start-Sleep -Milliseconds 300

Write-Step 'Removing existing VPrint Router printer queues'
$oldPrinters = @(Get-Printer -ErrorAction SilentlyContinue | Where-Object {
    $_.Name -eq $PrinterName -or $_.PortName -eq $portName -or $_.Name -eq 'Virtual Print Router'
})
foreach ($old in $oldPrinters) {
    Write-Host "    Removing printer '$($old.Name)' (port $($old.PortName))"
    try {
        Remove-Printer -Name $old.Name -ErrorAction Stop
    } catch {
        Write-Warning "Remove-Printer '$($old.Name)' failed: $($_.Exception.Message)"
    }
}

# ---- Install the application ------------------------------------------------
Write-Step "Copying application files to $InstallDir"
New-Item -ItemType Directory -Force $InstallDir | Out-Null
Copy-Item -Path $sourceExe -Destination $installedExe -Force
$guideSource = Join-Path $repoRoot 'docs\USER_GUIDE.md'
if (-not (Test-Path -LiteralPath $guideSource)) { $guideSource = Join-Path $repoRoot 'README.md' }
Copy-Item -Path $guideSource -Destination (Join-Path $InstallDir 'README.md') -Force -ErrorAction SilentlyContinue

# ---- Data directory and permissions -----------------------------------------
Write-Step "Preparing $dataRoot"
New-Item -ItemType Directory -Force $dataRoot, $queueDir, $logDir | Out-Null
& icacls.exe $dataRoot /grant '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' '*S-1-5-32-545:(OI)(CI)M' /T /C /Q | Out-Null
if ($LASTEXITCODE -ne 0) {
    throw "icacls failed to configure permissions on $dataRoot (exit code $LASTEXITCODE)."
}

# ---- Install the custom printer driver (spooler must be stopped) ------------
Write-Step "Installing printer driver '$driverName' (restarting Print Spooler)"
$driverSpoolerStopped = $false
try {
    Stop-Service -Name Spooler -Force -ErrorAction Stop
    $spooler.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
    $driverSpoolerStopped = $true

    New-Item -ItemType Directory -Force $spoolDriversDir | Out-Null
    Get-ChildItem -Path $spoolDriversDir -Filter 'vprinter*' -File -ErrorAction SilentlyContinue | ForEach-Object {
        $file = $_
        $removed = $false
        $lastError = $null
        for ($attempt = 1; $attempt -le 40; $attempt++) {
            try { Remove-Item -LiteralPath $file.FullName -Force -ErrorAction Stop; $removed = $true; break } catch {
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
                Write-Warning "Stale spool file '$($file.FullName)' is locked by another process and will be removed after the next Windows restart."
            } else {
                Write-Warning "Could not remove stale spool file '$($file.FullName)': $($lastError.Exception.Message)"
            }
        }
    }

    $copyError = $null
    for ($attempt = 1; $attempt -le 20; $attempt++) {
        try {
            Copy-Item -Path $sourceGpd -Destination (Join-Path $spoolDriversDir $driverGpdName) -Force -ErrorAction Stop
            Copy-Item -Path $sourcePipeline -Destination (Join-Path $spoolDriversDir $pipelineConfigName) -Force -ErrorAction Stop
            $copyError = $null
            break
        } catch {
            $copyError = $_
            Start-Sleep -Milliseconds 250
        }
    }
    if ($copyError) {
        throw "Could not copy printer driver files: $($copyError.Exception.Message)"
    }

    if (Test-Path $driverKey) {
        Remove-Item -Path $driverKey -Recurse -Force -ErrorAction Stop
    }
    $inbox = [Microsoft.Win32.Registry]::LocalMachine.OpenSubKey($baseDriverKey)
    if (-not $inbox) { throw "Registry key for '$baseDriverName' was not found." }
    $target = [Microsoft.Win32.Registry]::LocalMachine.CreateSubKey($driverKey)
    foreach ($valueName in $inbox.GetValueNames()) {
        $kind = $inbox.GetValueKind($valueName)
        $value = $inbox.GetValue($valueName, $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
        switch ($valueName) {
            'Data File'         { $value = $driverGpdName }
            'Dependent Files'   { $value = [string[]]@($pipelineConfigName) }
            'InfPath'           { $value = '' }
            'Provider'          { $value = 'VPrint Router' }
            'Manufacturer'      { $value = 'VPrint Router' }
        }
        if ($null -ne $value) { $target.SetValue($valueName, $value, $kind) }
    }
    $target.Close()
    $inbox.Close()
} finally {
    if ($driverSpoolerStopped) {
        if ((Get-Service -Name Spooler).Status -ne 'Running') {
            Start-Service -Name Spooler -ErrorAction SilentlyContinue
        }
        try { $spooler.WaitForStatus('Running', [TimeSpan]::FromSeconds(30)) } catch { }
    }
}

if ((Get-Service -Name Spooler).Status -ne 'Running') {
    throw 'Print Spooler failed to start after printer driver installation.'
}
$installedDriver = Get-PrinterDriver -Name $driverName -ErrorAction SilentlyContinue
if (-not $installedDriver) {
    throw "Printer driver '$driverName' did not appear after installation."
}
Write-Host "    Driver: $($installedDriver.Name) | GPD: $driverGpdName"

# ---- Register the port monitor (spooler must be stopped) --------------------
Write-Step 'Registering VPrint Router port monitor (restarting Print Spooler)'
$spoolerStopped = $false
try {
    Stop-Service -Name Spooler -Force -ErrorAction Stop
    $spooler.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
    $spoolerStopped = $true

    $copyError = $null
    for ($attempt = 1; $attempt -le 20; $attempt++) {
        try {
            Copy-Item -Path $sourceDll -Destination $system32Dll -Force -ErrorAction Stop
            $copyError = $null
            break
        } catch {
            $copyError = $_
            Start-Sleep -Milliseconds 250
        }
    }
    if ($copyError) {
        throw "Could not copy ${monitorDllName} to System32: $($copyError.Exception.Message)"
    }

    if (Test-Path $monitorKey) {
        Remove-Item -Path $monitorKey -Recurse -Force
    }
    New-Item -Path $monitorKey -Force | Out-Null
    New-ItemProperty -Path $monitorKey -Name 'Driver' -Value $monitorDllName -PropertyType String -Force | Out-Null
    New-Item -Path $monitorPortsKey -Force | Out-Null
    New-ItemProperty -Path $monitorPortsKey -Name $portName -Value '' -PropertyType String -Force | Out-Null
} finally {
    if ((Get-Service -Name Spooler).Status -ne 'Running') {
        Start-Service -Name Spooler -ErrorAction SilentlyContinue
    }
    try { $spooler.WaitForStatus('Running', [TimeSpan]::FromSeconds(30)) } catch { }
}

if ((Get-Service -Name Spooler).Status -ne 'Running') {
    throw 'Print Spooler failed to start after port monitor registration.'
}

# ---- Wait for the port and create the virtual printer -----------------------
Write-Step "Waiting for port $portName to appear"
$port = $null
$deadline = (Get-Date).AddSeconds(20)
do {
    $port = Get-PrinterPort -Name $portName -ErrorAction SilentlyContinue
    if ($port) { break }
    Start-Sleep -Milliseconds 500
} while ((Get-Date) -lt $deadline)

if (-not $port) {
    throw "Port $portName was not registered by the monitor. Check that $system32Dll exists and review PrintService event logs."
}
Write-Host "    Port: $($port.Name) | Monitor: $($port.PortMonitor)"

Write-Step "Creating virtual printer '$PrinterName'"
$existing = Get-Printer -Name $PrinterName -ErrorAction SilentlyContinue
if ($existing) {
    Remove-Printer -Name $PrinterName -ErrorAction Stop
}
try {
    Add-Printer -Name $PrinterName -DriverName $driverName -PortName $portName -ErrorAction Stop | Out-Null
} catch {
    throw "Could not create printer '$PrinterName' on port ${portName}: $($_.Exception.Message)"
}

$created = Get-Printer -Name $PrinterName -ErrorAction Stop
if ($created.PortName -ne $portName) {
    throw "Printer '$PrinterName' was created on an unexpected port '$($created.PortName)'."
}
if ($created.DriverName -ne $driverName) {
    throw "Printer '$PrinterName' was created with an unexpected driver '$($created.DriverName)'."
}
Write-Host "    Printer: $($created.Name) | Driver: $($created.DriverName) | Port: $($created.PortName)"

# App registry settings (read by both the monitor and the app).
if (-not (Test-Path $settingsKey)) { New-Item -Path $settingsKey -Force | Out-Null }
New-ItemProperty -Path $settingsKey -Name 'SpoolDirectory' -Value $queueDir -PropertyType String -Force | Out-Null
New-ItemProperty -Path $settingsKey -Name 'PrinterName' -Value $PrinterName -PropertyType String -Force | Out-Null
New-ItemProperty -Path $settingsKey -Name 'InstallDir' -Value $InstallDir -PropertyType String -Force | Out-Null
New-ItemProperty -Path $settingsKey -Name 'Version' -Value '1.4.1' -PropertyType String -Force | Out-Null
New-ItemProperty -Path $settingsKey -Name 'Edition' -Value 'Community' -PropertyType String -Force | Out-Null
New-ItemProperty -Path $settingsKey -Name 'BuildDate' -Value '2026-12-29' -PropertyType String -Force | Out-Null

# ---- Autostart and Start Menu shortcut --------------------------------------
if (-not $NoAutostart) {
    Write-Step 'Registering autostart (machine Run key)'
    New-ItemProperty -Path $runKey -Name $runValueName -Value "`"$installedExe`"" -PropertyType String -Force | Out-Null
} else {
    Remove-ItemProperty -Path $runKey -Name $runValueName -ErrorAction SilentlyContinue
}

try {
    $shell = New-Object -ComObject WScript.Shell
    $shortcut = $shell.CreateShortcut($shortcutPath)
    $shortcut.TargetPath = $installedExe
    $shortcut.WorkingDirectory = $InstallDir
    $shortcut.Description = 'VPrint Router - virtual printer job redirector'
    $shortcut.IconLocation = "$installedExe,0"
    $shortcut.Save()
} catch {
    Write-Warning "Could not create the Start Menu shortcut: $($_.Exception.Message)"
}

# ---- Start the app non-elevated ---------------------------------------------
if (-not $NoLaunch) {
    Write-Step 'Starting VPrint Router in the desktop session'
    try {
        # explorer.exe runs as the logged-in user, so the tray app starts without elevation.
        Start-Process -FilePath (Join-Path $env:WINDIR 'explorer.exe') -ArgumentList "`"$installedExe`""
        Start-Sleep -Seconds 2
        if (Get-Process -Name VPrintRouter -ErrorAction SilentlyContinue) {
            Write-Host '    VPrintRouter.exe is running.'
        } else {
            Write-Warning 'VPrintRouter.exe did not start automatically. Sign out and sign in again, or start it from the Start Menu.'
        }
    } catch {
        Write-Warning "Could not launch VPrintRouter.exe automatically: $($_.Exception.Message). Sign out and sign in again, or start it from the Start Menu."
    }
}

Write-Host ''
Write-Host 'VPrint Router installed.' -ForegroundColor Green
Write-Host "  Virtual printer : $PrinterName"
Write-Host "  Queue folder    : $queueDir"
Write-Host "  Application     : $installedExe"
Write-Host '  Print a document to the virtual printer and choose a target network printer in the window that appears.'
Write-Host '  Uninstall with installer\Uninstall.ps1 (Run as Administrator).'
