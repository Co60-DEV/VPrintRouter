using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace VPrintRouter.Services;

public static class AppPaths
{
    public const string DefaultVirtualPrinterName = "Virtual Print Router";
    public const string VirtualPortName = "VPRINTER:";

    private const string RegistryKeyPath = @"SOFTWARE\VPrintRouter";

    public static string DefaultQueueDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "VPrintRouter", "Queue");

    public static string QueueDirectory
    {
        get
        {
            try
            {
                using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(RegistryKeyPath);
                var configured = key?.GetValue("SpoolDirectory") as string;
                if (!string.IsNullOrWhiteSpace(configured))
                {
                    return configured;
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn($"Could not read SpoolDirectory from registry: {ex.Message}");
            }
            return DefaultQueueDirectory;
        }
    }

    public static string VirtualPrinterName
    {
        get
        {
            try
            {
                using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(RegistryKeyPath);
                var configured = key?.GetValue("PrinterName") as string;
                if (!string.IsNullOrWhiteSpace(configured))
                {
                    return configured;
                }
            }
            catch
            {
                // Fall through to the default name.
            }
            return DefaultVirtualPrinterName;
        }
    }
}
