using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Text;
using Microsoft.Win32;

namespace VPrintRouterSetup;

internal sealed class SetupException : Exception
{
    public SetupException(string message) : base(message)
    {
    }
}

/// <summary>Installs and removes VPrint Router: the virtual printer queue, the VPRINTER:
/// port monitor, the tray application, autostart, shortcut and the Apps &amp; Features entry.</summary>
internal sealed class InstallerEngine
{
    private readonly Action<int, string> _progress;
    private readonly Action<string> _log;

    private static readonly string PowerShellExe = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.System),
        @"WindowsPowerShell\v1.0\powershell.exe");

    private const string RemovePrintersScript = @"
$removed = @()
Get-Printer -ErrorAction SilentlyContinue | Where-Object {
    $_.Name -eq $env:VPRINT_PRINTER -or $_.PortName -eq $env:VPRINT_PORT -or $_.Name -eq 'Virtual Print Router'
} | ForEach-Object {
    $n = $_.Name
    Remove-Printer -Name $n -ErrorAction Stop
    $removed += $n
}
if ($removed.Count -gt 0) { 'REMOVED:' + ($removed -join '; ') } else { 'NONE' }
";

    private const string CreatePrinterScript = @"
$existing = Get-Printer -Name $env:VPRINT_PRINTER -ErrorAction SilentlyContinue
if ($existing) { Remove-Printer -Name $env:VPRINT_PRINTER -ErrorAction Stop }
Add-Printer -Name $env:VPRINT_PRINTER -DriverName $env:VPRINT_DRIVER -PortName $env:VPRINT_PORT -ErrorAction Stop | Out-Null
$p = Get-Printer -Name $env:VPRINT_PRINTER -ErrorAction Stop
if ($p.PortName -ne $env:VPRINT_PORT) { throw ""Принтер создан на неожиданном порту '$($p.PortName)'."" }
if ($p.DriverName -ne $env:VPRINT_DRIVER) { throw ""Принтер создан с неожиданным драйвером '$($p.DriverName)'."" }
'Принтер «' + $p.Name + '» создан: драйвер «' + $p.DriverName + '», порт ' + $p.PortName + '.'
";

    public InstallerEngine(Action<int, string> progress, Action<string> log)
    {
        _progress = progress;
        _log = log;
    }

    public static bool IsInstalled()
    {
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = hklm.OpenSubKey(SetupInfo.SettingsRegistryPath);
            if (key != null)
            {
                return true;
            }
        }
        catch
        {
            // Fall through to the file check.
        }
        return File.Exists(SetupInfo.InstalledExe);
    }

    /// <summary>Starts the installed tray app in the interactive desktop (non-elevated) via explorer.exe.</summary>
    public static void LaunchApp()
    {
        var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        Process.Start(new ProcessStartInfo(explorer, "\"" + SetupInfo.InstalledExe + "\"") { UseShellExecute = true });
    }

    private void Step(int percent, string status) => _progress(percent, status);

    private void Log(string line) => _log(line);

    public void Install()
    {
        string? payloadDir = null;
        try
        {
            Step(2, "Распаковка файлов установки…");
            payloadDir = ExtractPayload();
            var payloadExe = Path.Combine(payloadDir, "VPrintRouter.exe");
            var payloadDll = Path.Combine(payloadDir, "VPrintMon.dll");
            var payloadReadme = Path.Combine(payloadDir, "README.md");
            var payloadGpd = Path.Combine(payloadDir, SetupInfo.DriverGpdName);
            var payloadPipeline = Path.Combine(payloadDir, SetupInfo.PipelineConfigName);
            foreach (var file in new[] { payloadExe, payloadDll, payloadReadme, payloadGpd, payloadPipeline })
            {
                if (!File.Exists(file))
                {
                    throw new SetupException("В составе установщика отсутствует файл " + Path.GetFileName(file) + ".");
                }
            }

            Step(6, "Проверка компонентов печати Windows…");
            Log("Проверка базового драйвера «" + SetupInfo.BaseDriverName + "»…");
            var driver = RunPowerShell(
                "if (Get-PrinterDriver -Name $env:VPRINT_BASE_DRIVER -ErrorAction SilentlyContinue) { 'OK' } else { 'MISSING' }",
                new Dictionary<string, string?> { ["VPRINT_BASE_DRIVER"] = SetupInfo.BaseDriverName });
            if (!driver.Contains("OK", StringComparison.Ordinal))
            {
                throw new SetupException(
                    "В системе не найден базовый драйвер «" + SetupInfo.BaseDriverName + "». Он входит в стандартные компоненты печати Windows (prnms003.inf). Восстановите компоненты печати Windows и повторите установку.");
            }
            Log("  Базовый драйвер найден.");

            Step(11, "Остановка запущенных приложений VPrint Router…");
            StopAppProcesses();

            Step(16, "Удаление прежних очередей VPrint Router…");
            EnsureSpoolerRunning();
            var removed = RunPowerShell(RemovePrintersScript, PrinterEnv());
            if (removed.StartsWith("REMOVED:", StringComparison.Ordinal))
            {
                Log("  Удалены прежние очереди: " + removed.Substring("REMOVED:".Length).Trim());
            }
            else
            {
                Log("  Прежних очередей нет.");
            }

            Step(24, "Копирование файлов программы…");
            Directory.CreateDirectory(SetupInfo.InstallDir);
            File.Copy(payloadExe, SetupInfo.InstalledExe, true);
            File.Copy(payloadReadme, Path.Combine(SetupInfo.InstallDir, "README.md"), true);
            CopySetupForUninstall();
            Log("  Файлы скопированы в " + SetupInfo.InstallDir + ", копия установщика — " + SetupInfo.InstalledSetup);

            Step(31, "Подготовка папки очереди…");
            Directory.CreateDirectory(SetupInfo.DataRoot);
            Directory.CreateDirectory(SetupInfo.QueueDir);
            Directory.CreateDirectory(SetupInfo.LogDir);
            GrantDataPermissions();
            Log("  Папка очереди: " + SetupInfo.QueueDir);

            Step(39, "Установка драйвера виртуального принтера (перезапуск спулера)…");
            InstallPrinterDriver(payloadGpd, payloadPipeline);
            Log("  Драйвер «" + SetupInfo.DriverName + "» установлен: " +
                SetupInfo.DriverGpdName + ", " + SetupInfo.PipelineConfigName + ".");

            Step(50, "Регистрация монитора порта (перезапуск спулера)…");
            RegisterMonitor(payloadDll);
            Log("  Монитор «VPrint Router Monitor» и порт " + SetupInfo.PortName + " зарегистрированы.");

            Step(59, "Ожидание порта " + SetupInfo.PortName + "…");
            WaitForPort();
            Log("  Порт " + SetupInfo.PortName + " доступен.");

            Step(68, "Создание виртуального принтера «" + SetupInfo.PrinterName + "»…");
            var created = RunPowerShell(CreatePrinterScript, PrinterEnv());
            Log("  " + created);

            Step(78, "Запись параметров в реестр…");
            WriteSettingsRegistry();
            Log("  Параметры записаны в HKLM\\SOFTWARE\\VPrintRouter.");

            Step(86, "Настройка автозапуска и ярлыка…");
            WriteRunEntry();
            try
            {
                CreateShortcut();
                Log("  Автозапуск и ярлык «VPrint Router» созданы.");
            }
            catch (Exception ex)
            {
                Log("  Предупреждение: не удалось создать ярлык в меню «Пуск»: " + ex.Message);
            }

            Step(93, "Регистрация в списке установленных программ…");
            WriteUninstallEntry();
            Log("  Программа зарегистрирована в «Установленных приложениях».");

            Step(100, "Установка завершена.");
            Log("Установка VPrint Router завершена успешно.");
        }
        finally
        {
            if (payloadDir != null)
            {
                TryDeleteDirectory(payloadDir, quiet: true);
            }
        }
    }

    public void Uninstall()
    {
        Step(4, "Остановка запущенных приложений VPrint Router…");
        StopAppProcesses();

        Step(14, "Удаление виртуального принтера…");
        try
        {
            EnsureSpoolerRunning();
            var removed = RunPowerShell(RemovePrintersScript, PrinterEnv());
            if (removed.StartsWith("REMOVED:", StringComparison.Ordinal))
            {
                Log("  Удалены очереди: " + removed.Substring("REMOVED:".Length).Trim());
            }
            else
            {
                Log("  Очередей VPrint Router нет.");
            }
        }
        catch (Exception ex)
        {
            Log("  Предупреждение: не удалось удалить очереди принтеров: " + ex.Message);
        }

        Step(28, "Удаление автозапуска и ярлыка…");
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var run = hklm.OpenSubKey(SetupInfo.RunRegistryPath, writable: true);
            run?.DeleteValue(SetupInfo.RunValueName, false);
        }
        catch (Exception ex)
        {
            Log("  Предупреждение: не удалось удалить запись автозапуска: " + ex.Message);
        }
        TryDeleteFile(SetupInfo.ShortcutPath);

        Step(40, "Удаление драйвера виртуального принтера и монитора порта (перезапуск спулера)…");
        try
        {
            StopSpooler();
            try
            {
                if (RemovePrinterDriver())
                {
                    Log("  Драйвер «" + SetupInfo.DriverName + "» и его файлы удалены.");
                }
                else
                {
                    Log("  Драйвер «" + SetupInfo.DriverName + "» удалён; занятые файлы помечены для удаления после перезагрузки Windows.");
                }
            }
            catch (Exception ex)
            {
                Log("  Предупреждение: не удалось удалить драйвер виртуального принтера: " + ex.Message);
            }

            try
            {
                using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var monitors = hklm.OpenSubKey(SetupInfo.MonitorsRegistryPath, writable: true);
                monitors?.DeleteSubKeyTree(SetupInfo.MonitorKeyName, false);
            }
            catch (Exception ex)
            {
                Log("  Предупреждение: не удалось удалить раздел реестра монитора: " + ex.Message);
            }

            Exception? removeError = null;
            for (var attempt = 1; attempt <= 20; attempt++)
            {
                try
                {
                    if (File.Exists(SetupInfo.System32Dll))
                    {
                        File.Delete(SetupInfo.System32Dll);
                    }
                    removeError = null;
                    break;
                }
                catch (Exception ex)
                {
                    removeError = ex;
                    Thread.Sleep(250);
                }
            }
            if (removeError != null)
            {
                Log("  Предупреждение: не удалось удалить VPrintMon.dll из System32: " + removeError.Message);
            }
            else
            {
                Log("  Монитор порта и VPrintMon.dll удалены.");
            }
        }
        catch (Exception ex)
        {
            Log("  Предупреждение: не удалось удалить монитор порта: " + ex.Message);
        }
        finally
        {
            try
            {
                StartSpooler();
            }
            catch (Exception ex)
            {
                Log("  Предупреждение: не удалось запустить спулер: " + ex.Message);
            }
        }

        Step(56, "Удаление параметров реестра…");
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            try { hklm.DeleteSubKeyTree(SetupInfo.SettingsRegistryPath, false); } catch { }
            try { hklm.DeleteSubKeyTree(SetupInfo.UninstallRegistryPath, false); } catch { }
        }
        catch (Exception ex)
        {
            Log("  Предупреждение: не удалось удалить параметры реестра: " + ex.Message);
        }

        Step(70, "Удаление файлов программы…");
        var runningInstalledSetup = IsRunningInstalledSetup();
        foreach (var name in new[] { "VPrintRouter.exe", "VPrintMon.dll", "README.md", "Uninstall.ps1", "Uninstall.cmd" })
        {
            TryDeleteFile(Path.Combine(SetupInfo.InstallDir, name));
        }
        if (!runningInstalledSetup)
        {
            TryDeleteFile(SetupInfo.InstalledSetup);
            try
            {
                if (Directory.Exists(SetupInfo.InstallDir) && !Directory.EnumerateFileSystemEntries(SetupInfo.InstallDir).Any())
                {
                    Directory.Delete(SetupInfo.InstallDir, true);
                    Log("  Папка " + SetupInfo.InstallDir + " удалена.");
                }
                else if (Directory.Exists(SetupInfo.InstallDir))
                {
                    Log("  В папке " + SetupInfo.InstallDir + " остались посторонние файлы — папка сохранена.");
                }
            }
            catch (Exception ex)
            {
                Log("  Предупреждение: не удалось удалить папку программы: " + ex.Message);
            }
        }

        Step(86, "Удаление очереди, журналов и настроек пользователя…");
        TryDeleteDirectory(SetupInfo.DataRoot, quiet: false);
        TryDeleteDirectory(SetupInfo.UserRoamingDir, quiet: false);
        TryDeleteDirectory(SetupInfo.UserLocalDir, quiet: false);

        Step(100, "Удаление завершено.");
        if (runningInstalledSetup)
        {
            Log("  Установщик удалит себя и папку установки после закрытия окна.");
        }
        Log("VPrint Router удалён.");
    }

    // ------------------------------------------------------------------ helpers

    private static string ExtractPayload()
    {
        var assembly = Assembly.GetExecutingAssembly();
        using var stream = assembly.GetManifestResourceStream("payload.zip")
            ?? throw new SetupException("Встроенный архив установки не найден. Пересоберите установщик.");
        var dir = Path.Combine(Path.GetTempPath(), "VPrintRouterSetup_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        ZipFile.ExtractToDirectory(stream, dir);
        return dir;
    }

    private static Dictionary<string, string?> PrinterEnv() => new()
    {
        ["VPRINT_PRINTER"] = SetupInfo.PrinterName,
        ["VPRINT_DRIVER"] = SetupInfo.DriverName,
        ["VPRINT_PORT"] = SetupInfo.PortName
    };

    private void StopAppProcesses()
    {
        var stopped = 0;
        foreach (var process in Process.GetProcessesByName("VPrintRouter"))
        {
            try
            {
                process.Kill();
                process.WaitForExit(3000);
                stopped++;
            }
            catch
            {
                // Best effort.
            }
            finally
            {
                process.Dispose();
            }
        }
        if (stopped > 0)
        {
            Log("  Остановлено процессов VPrintRouter: " + stopped);
            Thread.Sleep(300);
        }
        else
        {
            Log("  Запущенных приложений VPrint Router нет.");
        }
    }

    private void GrantDataPermissions()
    {
        var icacls = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "icacls.exe");
        var (code, output) = RunProcess(icacls, new[]
        {
            SetupInfo.DataRoot, "/grant",
            "*S-1-5-18:(OI)(CI)F", "*S-1-5-32-544:(OI)(CI)F", "*S-1-5-32-545:(OI)(CI)M",
            "/T", "/C", "/Q"
        });
        if (code != 0)
        {
            throw new SetupException("Не удалось настроить права на папку очереди: " + output);
        }
    }

    /// <summary>Installs the custom v3 XPS driver profile used by the virtual printer.
    /// The inbox "Microsoft enhanced Point and Print compatibility driver" is cloned under
    /// a separate driver name with our own GPD/pipeline config, so inbox files are never
    /// modified. The spooler must be stopped while files and the driver key are replaced.</summary>
    private void InstallPrinterDriver(string payloadGpd, string payloadPipeline)
    {
        var spoolerStopped = false;
        try
        {
            StopSpooler();
            spoolerStopped = true;

            Directory.CreateDirectory(SetupInfo.SpoolDriversDir);
            DeleteDriverSpoolFiles();

            Exception? copyError = null;
            for (var attempt = 1; attempt <= 20; attempt++)
            {
                try
                {
                    File.Copy(payloadGpd, SetupInfo.DriverGpdPath, true);
                    File.Copy(payloadPipeline, SetupInfo.PipelineConfigPath, true);
                    copyError = null;
                    break;
                }
                catch (Exception ex)
                {
                    copyError = ex;
                    Thread.Sleep(250);
                }
            }
            if (copyError != null)
            {
                throw new SetupException("Не удалось скопировать файлы драйвера виртуального принтера: " + copyError.Message);
            }

            RegisterCustomDriverKey();
        }
        finally
        {
            if (spoolerStopped)
            {
                try
                {
                    StartSpooler();
                }
                catch (Exception ex)
                {
                    Log("  Предупреждение: не удалось запустить спулер: " + ex.Message);
                }
            }
        }

        if (!IsSpoolerRunning())
        {
            throw new SetupException("Служба «Диспетчер печати» (Spooler) не запустилась после установки драйвера виртуального принтера.");
        }

        var visible = RunPowerShell(
            "if (Get-PrinterDriver -Name $env:VPRINT_DRIVER -ErrorAction SilentlyContinue) { 'OK' } else { 'MISSING' }",
            new Dictionary<string, string?> { ["VPRINT_DRIVER"] = SetupInfo.DriverName });
        if (!visible.Contains("OK", StringComparison.Ordinal))
        {
            throw new SetupException(
                "Драйвер «" + SetupInfo.DriverName + "» не появился в системе после установки. Проверьте файл " +
                SetupInfo.DriverGpdPath + " и журнал установки.");
        }
    }

    private static void RegisterCustomDriverKey()
    {
        using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var drivers = hklm.OpenSubKey(SetupInfo.DriversRegistryPath, writable: true)
            ?? throw new SetupException("Не удалось открыть раздел реестра драйверов печати.");
        using var inbox = drivers.OpenSubKey(SetupInfo.BaseDriverName)
            ?? throw new SetupException(
                "В системе не найден базовый драйвер «" + SetupInfo.BaseDriverName + "» (prnms003.inf).");

        drivers.DeleteSubKeyTree(SetupInfo.DriverName, false);
        using var target = drivers.CreateSubKey(SetupInfo.DriverName, true)
            ?? throw new SetupException("Не удалось создать раздел реестра драйвера «" + SetupInfo.DriverName + "».");

        foreach (var name in inbox.GetValueNames())
        {
            var kind = inbox.GetValueKind(name);
            var value = inbox.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            switch (name)
            {
                case "Data File":
                    value = SetupInfo.DriverGpdName;
                    break;
                case "Dependent Files":
                    value = new[] { SetupInfo.PipelineConfigName };
                    break;
                case "InfPath":
                    value = string.Empty;
                    break;
                case "Provider":
                case "Manufacturer":
                    value = "VPrint Router";
                    break;
            }

            if (value != null)
            {
                target.SetValue(name, value, kind);
            }
        }
    }

    /// <summary>Removes the custom driver key and its spool files. Call with the spooler stopped.
    /// Returns false when a locked spool file was scheduled for deletion on the next reboot.</summary>
    private static bool RemovePrinterDriver()
    {
        using (var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
        using (var drivers = hklm.OpenSubKey(SetupInfo.DriversRegistryPath, writable: true))
        {
            drivers?.DeleteSubKeyTree(SetupInfo.DriverName, false);
        }
        return DeleteDriverSpoolFiles();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RmUniqueProcess
    {
        public int ProcessId;
        public System.Runtime.InteropServices.ComTypes.FILETIME ProcessStartTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RmProcessInfo
    {
        public RmUniqueProcess Process;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string AppName;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string ServiceShortName;

        public int ApplicationType;
        public uint AppStatus;
        public uint TSSessionId;

        [MarshalAs(UnmanagedType.Bool)]
        public bool Restartable;
    }

    private const int MoveFileDelayUntilReboot = 0x4;
    private const int ErrorMoreData = 234;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool MoveFileEx(string existingFileName, string? newFileName, int flags);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint sessionHandle, int sessionFlags, string sessionKey);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint sessionHandle);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(
        uint sessionHandle,
        uint fileCount,
        string[] fileNames,
        uint applicationCount,
        IntPtr applications,
        uint serviceCount,
        IntPtr serviceNames);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmGetList(
        uint sessionHandle,
        out uint processesNeeded,
        ref uint processCount,
        [In, Out] RmProcessInfo[]? processInfo,
        ref uint rebootReasons);

    /// <summary>Returns process IDs that currently hold an open handle to the file (Restart Manager).</summary>
    private static List<int> GetLockingProcessIds(string path)
    {
        var result = new List<int>();
        uint session;
        try
        {
            if (RmStartSession(out session, 0, Guid.NewGuid().ToString("N")) != 0)
            {
                return result;
            }
        }
        catch
        {
            return result;
        }

        try
        {
            if (RmRegisterResources(session, 1, new[] { path }, 0, IntPtr.Zero, 0, IntPtr.Zero) != 0)
            {
                return result;
            }

            uint needed = 0;
            uint count = 0;
            uint reasons = 0;
            var rc = RmGetList(session, out needed, ref count, null, ref reasons);
            if (rc != ErrorMoreData || needed == 0)
            {
                return result;
            }

            count = needed;
            var info = new RmProcessInfo[count];
            rc = RmGetList(session, out needed, ref count, info, ref reasons);
            if (rc == 0)
            {
                for (var i = 0; i < count; i++)
                {
                    result.Add(info[i].Process.ProcessId);
                }
            }
        }
        catch
        {
            // Restart Manager is only an additional fallback; ignore failures.
        }
        finally
        {
            RmEndSession(session);
        }

        return result;
    }

    /// <summary>Deletes vprinter* files (GPD, pipeline config and compiled .BUD cache) from the x64 spool directory.
    /// Returns false if a file could not be deleted now and was scheduled for deletion on reboot.</summary>
    private static bool DeleteDriverSpoolFiles()
    {
        if (!Directory.Exists(SetupInfo.SpoolDriversDir))
        {
            return true;
        }

        foreach (var file in Directory.EnumerateFiles(SetupInfo.SpoolDriversDir, "vprinter*"))
        {
            // The spooler or a filter host may release the compiled .BUD cache with a short delay.
            if (TryDeleteSpoolFile(file, attempts: 20))
            {
                continue;
            }

            // WMI Provider Host (WmiPrvSE.exe) may keep vprinter.BUD open after printer management
            // queries (Get-Printer, Get-PrintConfiguration, Windows Settings). It restarts on demand,
            // so stop only that process and retry the delete.
            foreach (var pid in GetLockingProcessIds(file))
            {
                try
                {
                    using var process = Process.GetProcessById(pid);
                    if (string.Equals(process.ProcessName, "WmiPrvSE", StringComparison.OrdinalIgnoreCase))
                    {
                        process.Kill();
                        process.WaitForExit(3000);
                    }
                }
                catch
                {
                    // The process may have exited or be inaccessible; the retry below will tell.
                }
            }

            if (TryDeleteSpoolFile(file, attempts: 20))
            {
                continue;
            }

            // Last resort: remove the locked file on the next reboot instead of leaving it behind silently.
            if (MoveFileEx(file, null, MoveFileDelayUntilReboot))
            {
                SetupLog.Write("  Файл драйвера " + file + " занят другим процессом и будет удалён после перезагрузки Windows.");
            }
            else
            {
                SetupLog.Write("  Предупреждение: не удалось удалить файл драйвера " + file + ": " +
                    new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()).Message);
            }
        }

        return !Directory.EnumerateFiles(SetupInfo.SpoolDriversDir, "vprinter*").Any();
    }

    private static bool TryDeleteSpoolFile(string file, int attempts)
    {
        Exception? lastError = null;
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            try
            {
                if (!File.Exists(file))
                {
                    return true;
                }
                File.Delete(file);
                return true;
            }
            catch (Exception ex)
            {
                lastError = ex;
                if (attempt < attempts)
                {
                    Thread.Sleep(250);
                }
            }
        }

        if (lastError != null && attempts > 1)
        {
            SetupLog.Write("  Не удалось удалить " + file + " с попытки " + attempts + ": " + lastError.Message);
        }
        return !File.Exists(file);
    }

    private void RegisterMonitor(string payloadDll)
    {
        var spoolerStopped = false;
        try
        {
            StopSpooler();
            spoolerStopped = true;

            Exception? copyError = null;
            for (var attempt = 1; attempt <= 20; attempt++)
            {
                try
                {
                    File.Copy(payloadDll, SetupInfo.System32Dll, true);
                    copyError = null;
                    break;
                }
                catch (Exception ex)
                {
                    copyError = ex;
                    Thread.Sleep(250);
                }
            }
            if (copyError != null)
            {
                throw new SetupException("Не удалось скопировать VPrintMon.dll в System32: " + copyError.Message);
            }

            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var monitors = hklm.OpenSubKey(SetupInfo.MonitorsRegistryPath, writable: true)
                ?? throw new SetupException("Не удалось открыть раздел реестра мониторов печати.");
            monitors.DeleteSubKeyTree(SetupInfo.MonitorKeyName, false);
            using var monitor = monitors.CreateSubKey(SetupInfo.MonitorKeyName, true)!;
            monitor.SetValue("Driver", SetupInfo.MonitorDllName, RegistryValueKind.String);
            using var ports = monitor.CreateSubKey("Ports", true)!;
            ports.SetValue(SetupInfo.PortName, string.Empty, RegistryValueKind.String);
        }
        finally
        {
            if (spoolerStopped)
            {
                try
                {
                    StartSpooler();
                }
                catch (Exception ex)
                {
                    Log("  Предупреждение: не удалось запустить спулер: " + ex.Message);
                }
            }
        }

        if (!IsSpoolerRunning())
        {
            throw new SetupException("Служба «Диспетчер печати» (Spooler) не запустилась после регистрации монитора порта.");
        }
    }

    private void WaitForPort()
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            var result = RunPowerShell(
                "if (Get-PrinterPort -Name $env:VPRINT_PORT -ErrorAction SilentlyContinue) { 'YES' } else { 'NO' }",
                new Dictionary<string, string?> { ["VPRINT_PORT"] = SetupInfo.PortName });
            if (result.Contains("YES", StringComparison.Ordinal))
            {
                return;
            }
            Thread.Sleep(500);
        }
        throw new SetupException(
            "Порт " + SetupInfo.PortName + " не зарегистрирован монитором. Проверьте, что файл C:\\Windows\\System32\\VPrintMon.dll на месте, и повторите установку.");
    }

    private static void WriteSettingsRegistry()
    {
        using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = hklm.CreateSubKey(SetupInfo.SettingsRegistryPath, true)!;
        key.SetValue("SpoolDirectory", SetupInfo.QueueDir, RegistryValueKind.String);
        key.SetValue("PrinterName", SetupInfo.PrinterName, RegistryValueKind.String);
        key.SetValue("InstallDir", SetupInfo.InstallDir, RegistryValueKind.String);
        key.SetValue("Version", SetupInfo.Version, RegistryValueKind.String);
        key.SetValue("Edition", SetupInfo.Edition, RegistryValueKind.String);
        key.SetValue("BuildDate", SetupInfo.BuildDate, RegistryValueKind.String);
    }

    private static void WriteRunEntry()
    {
        using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var run = hklm.CreateSubKey(SetupInfo.RunRegistryPath, true)!;
        run.SetValue(SetupInfo.RunValueName, "\"" + SetupInfo.InstalledExe + "\"", RegistryValueKind.String);
    }

    private void CreateShortcut()
    {
        var env = new Dictionary<string, string?>
        {
            ["VPRINT_LNK"] = SetupInfo.ShortcutPath,
            ["VPRINT_TARGET"] = SetupInfo.InstalledExe,
            ["VPRINT_WORKDIR"] = SetupInfo.InstallDir
        };
        RunPowerShell(@"
$shell = New-Object -ComObject WScript.Shell
$sc = $shell.CreateShortcut($env:VPRINT_LNK)
$sc.TargetPath = $env:VPRINT_TARGET
$sc.WorkingDirectory = $env:VPRINT_WORKDIR
$sc.Description = 'VPrint Router - virtual printer job redirector'
$sc.IconLocation = $env:VPRINT_TARGET + ',0'
$sc.Save()
'OK'", env);
    }

    private static void WriteUninstallEntry()
    {
        using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = hklm.CreateSubKey(SetupInfo.UninstallRegistryPath, true)!;
        key.SetValue("DisplayName", SetupInfo.ProductName, RegistryValueKind.String);
        key.SetValue("DisplayVersion", SetupInfo.Version, RegistryValueKind.String);
        key.SetValue("Publisher", SetupInfo.Publisher, RegistryValueKind.String);
        key.SetValue("DisplayIcon", SetupInfo.InstalledExe + ",0", RegistryValueKind.String);
        key.SetValue("InstallLocation", SetupInfo.InstallDir, RegistryValueKind.String);
        key.SetValue("UninstallString", "\"" + SetupInfo.InstalledSetup + "\" /uninstall", RegistryValueKind.String);
        key.SetValue("QuietUninstallString", "\"" + SetupInfo.InstalledSetup + "\" /uninstall /S", RegistryValueKind.String);
        key.SetValue("URLInfoAbout", "https://" + SetupInfo.Website, RegistryValueKind.String);
        key.SetValue("HelpLink", "https://" + SetupInfo.Website, RegistryValueKind.String);
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        key.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"), RegistryValueKind.String);
        try
        {
            var bytes = new FileInfo(SetupInfo.InstalledExe).Length + new FileInfo(SetupInfo.InstalledSetup).Length;
            var sizeKb = (int)Math.Max(1, bytes / 1024);
            key.SetValue("EstimatedSize", sizeKb, RegistryValueKind.DWord);
        }
        catch
        {
            // Optional value.
        }
    }

    /// <summary>Copies this setup into the install directory so that Apps &amp; Features can start
    /// its own uninstaller (<c>VPrintRouterSetup.exe /uninstall</c>).</summary>
    private void CopySetupForUninstall()
    {
        var source = Environment.ProcessPath;
        if (string.IsNullOrEmpty(source) || !File.Exists(source))
        {
            throw new SetupException("Не удалось определить путь к установщику. Пересоберите установщик.");
        }
        var sourceFull = Path.GetFullPath(source);
        var destFull = Path.GetFullPath(SetupInfo.InstalledSetup);
        if (string.Equals(sourceFull, destFull, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // Close a copy of the installed setup left open from a previous run, so that it can be replaced.
        foreach (var process in Process.GetProcessesByName("VPrintRouterSetup"))
        {
            try
            {
                if (process.Id != Environment.ProcessId &&
                    string.Equals(process.MainModule?.FileName, destFull, StringComparison.OrdinalIgnoreCase))
                {
                    process.Kill();
                    process.WaitForExit(3000);
                }
            }
            catch
            {
                // Best effort.
            }
            finally
            {
                process.Dispose();
            }
        }

        File.Copy(sourceFull, destFull, true);
    }

    private static bool IsRunningInstalledSetup()
    {
        var current = Environment.ProcessPath;
        return !string.IsNullOrEmpty(current) &&
               string.Equals(Path.GetFullPath(current), Path.GetFullPath(SetupInfo.InstalledSetup), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>When called from the copy installed in Program Files, schedules removal of that
    /// running copy and the install folder after this process exits. Must be called right before
    /// the process terminates (a running executable cannot delete itself).</summary>
    public static void ScheduleSelfCleanupIfNeeded()
    {
        if (IsRunningInstalledSetup())
        {
            ScheduleSelfCleanup();
        }
    }

    private static void ScheduleSelfCleanup()
    {
        static string Quote(string value) => "'" + value.Replace("'", "''") + "'";
        var setup = Quote(SetupInfo.InstalledSetup);
        var dir = Quote(SetupInfo.InstallDir);
        var script =
            "$ErrorActionPreference='SilentlyContinue'; " +
            "Start-Sleep -Milliseconds 800; " +
            "for ($i = 0; $i -lt 30; $i++) { " +
                "Remove-Item -LiteralPath " + setup + " -Force -ErrorAction SilentlyContinue; " +
                "if (-not (Test-Path -LiteralPath " + setup + ")) { break }; " +
                "Start-Sleep -Milliseconds 500 " +
            "}; " +
            "if ((Test-Path -LiteralPath " + dir + ") -and -not (Get-ChildItem -LiteralPath " + dir + " -Force | Select-Object -First 1)) { " +
                "Remove-Item -LiteralPath " + dir + " -Force -ErrorAction SilentlyContinue " +
            "}";
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        try
        {
            Process.Start(new ProcessStartInfo(
                PowerShellExe,
                "-NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand " + encoded)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            });
        }
        catch (Exception ex)
        {
            SetupLog.Write("  Предупреждение: не удалось запланировать самоудаление установщика: " + ex.Message);
        }
    }

    private static void EnsureSpoolerRunning()
    {
        using var sc = new ServiceController("Spooler");
        if (sc.Status != ServiceControllerStatus.Running)
        {
            try
            {
                if (sc.Status != ServiceControllerStatus.StartPending)
                {
                    sc.Start();
                }
                sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
            }
            catch
            {
                RunPowerShell("Start-Service -Name Spooler -ErrorAction Stop; (Get-Service Spooler).WaitForStatus('Running', [TimeSpan]::FromSeconds(30))");
            }
        }
    }

    private static void StopSpooler()
    {
        try
        {
            using var sc = new ServiceController("Spooler");
            if (sc.Status != ServiceControllerStatus.Stopped)
            {
                sc.Stop();
                sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
            }
        }
        catch
        {
            RunPowerShell("Stop-Service -Name Spooler -Force -ErrorAction Stop; (Get-Service Spooler).WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))");
        }
    }

    private static void StartSpooler()
    {
        using var sc = new ServiceController("Spooler");
        if (sc.Status != ServiceControllerStatus.Running)
        {
            try
            {
                if (sc.Status != ServiceControllerStatus.StartPending)
                {
                    sc.Start();
                }
                sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
            }
            catch
            {
                RunPowerShell("Start-Service -Name Spooler -ErrorAction Stop; (Get-Service Spooler).WaitForStatus('Running', [TimeSpan]::FromSeconds(30))");
            }
        }
    }

    private static bool IsSpoolerRunning()
    {
        using var sc = new ServiceController("Spooler");
        return sc.Status == ServiceControllerStatus.Running;
    }

    private void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex)
        {
            Log("  Предупреждение: не удалось удалить " + path + ": " + ex.Message);
        }
    }

    private void TryDeleteDirectory(string path, bool quiet)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, true);
            }
        }
        catch (Exception ex)
        {
            if (!quiet)
            {
                Log("  Предупреждение: не удалось удалить " + path + ": " + ex.Message);
            }
        }
    }

    private static string RunPowerShell(string script, IDictionary<string, string?>? env = null)
    {
        var wrapped =
            "$ProgressPreference='SilentlyContinue'; $ErrorActionPreference='Stop'; " +
            "[Console]::OutputEncoding=[Text.Encoding]::UTF8; " +
            "try { " + script + " } catch { [Console]::Error.WriteLine($_.Exception.Message); exit 1 }";
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(wrapped));
        var (code, output) = RunProcess(
            PowerShellExe,
            new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", encoded },
            env);
        if (code != 0)
        {
            throw new SetupException(string.IsNullOrWhiteSpace(output)
                ? "Команда PowerShell завершилась с кодом " + code + "."
                : output);
        }
        return output;
    }

    private static (int Code, string Output) RunProcess(
        string fileName,
        IEnumerable<string> arguments,
        IDictionary<string, string?>? env = null)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in arguments)
        {
            psi.ArgumentList.Add(argument);
        }
        if (env != null)
        {
            foreach (var pair in env)
            {
                psi.Environment[pair.Key] = pair.Value;
            }
        }

        using var process = Process.Start(psi)
            ?? throw new SetupException("Не удалось запустить " + fileName + ".");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        var output = (stdoutTask.Result + "\n" + stderrTask.Result).Trim();
        return (process.ExitCode, output);
    }
}
