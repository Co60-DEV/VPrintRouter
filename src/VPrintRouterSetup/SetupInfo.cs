using VPrintRouter.Shared;

namespace VPrintRouterSetup;

/// <summary>Constants shared by the installer and uninstaller logic.</summary>
internal static class SetupInfo
{
    public const string ProductName = ProductInfo.Name;
    public const string Version = ProductInfo.Version;
    public const string Edition = ProductInfo.Edition;
    public const string BuildDate = ProductInfo.BuildDate;
    public const string Publisher = ProductInfo.Developer;
    public const string Website = ProductInfo.Website;

    public const string PrinterName = "Virtual Print Router";
    public const string DriverName = "VPrint Router virtual printer driver";
    public const string BaseDriverName = "Microsoft enhanced Point and Print compatibility driver";
    public const string DriverGpdName = "vprinter.gpd";
    public const string PipelineConfigName = "vprinter-pipelineconfig.xml";
    public const string PortName = "VPRINTER:";
    public const string MonitorKeyName = "VPrint Router Monitor";
    public const string MonitorDllName = "VPrintMon.dll";
    public const string RunValueName = "VPrintRouter";

    public const string MonitorsRegistryPath = @"SYSTEM\CurrentControlSet\Control\Print\Monitors";
    public const string DriversRegistryPath = @"SYSTEM\CurrentControlSet\Control\Print\Environments\Windows x64\Drivers\Version-3";
    public const string SettingsRegistryPath = @"SOFTWARE\VPrintRouter";
    public const string RunRegistryPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    public const string UninstallRegistryPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\VPrintRouter";

    public static string InstallDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "VPrintRouter");

    public static string InstalledExe => Path.Combine(InstallDir, "VPrintRouter.exe");

    public static string InstalledSetup => Path.Combine(InstallDir, "VPrintRouterSetup.exe");

    public static string System32Dll =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), MonitorDllName);

    public static string SpoolDriversDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"spool\DRIVERS\x64\3");

    public static string DriverGpdPath => Path.Combine(SpoolDriversDir, DriverGpdName);

    public static string PipelineConfigPath => Path.Combine(SpoolDriversDir, PipelineConfigName);

    public static string DataRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "VPrintRouter");

    public static string QueueDir => Path.Combine(DataRoot, "Queue");

    public static string LogDir => Path.Combine(DataRoot, "logs");

    public static string ShortcutPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), "VPrint Router.lnk");

    public static string UserRoamingDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VPrintRouter");

    public static string UserLocalDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VPrintRouter");
}

/// <summary>Writes the setup journal to %TEMP%\VPrintRouterSetup.log.</summary>
internal static class SetupLog
{
    private static readonly object Gate = new();

    public static string FilePath => Path.Combine(Path.GetTempPath(), "VPrintRouterSetup.log");

    public static void Start()
    {
        lock (Gate)
        {
            try
            {
                File.WriteAllText(
                    FilePath,
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] VPrint Router Setup {SetupInfo.Version} {SetupInfo.Edition} (build {SetupInfo.BuildDate}){Environment.NewLine}",
                    new System.Text.UTF8Encoding(false));
            }
            catch
            {
                // The journal is best-effort only.
            }
        }
    }

    public static void Write(string message)
    {
        lock (Gate)
        {
            try
            {
                File.AppendAllText(
                    FilePath,
                    $"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}",
                    new System.Text.UTF8Encoding(false));
            }
            catch
            {
                // The journal is best-effort only.
            }
        }
    }
}
