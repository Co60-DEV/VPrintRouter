using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using VPrintRouter.Models;

namespace VPrintRouter.Services;

/// <summary>Enumerates Windows print queues and classifies network vs. local ones.</summary>
public static class PrinterEnumerator
{
    private const string TcpIpPortsKey =
        @"SYSTEM\CurrentControlSet\Control\Print\Monitors\Standard TCP/IP Port\Ports";
    private const string WsdPortsKey =
        @"SYSTEM\CurrentControlSet\Control\Print\Monitors\WSD Port\Ports";
    private const string InternetPrintPortsKey =
        @"SYSTEM\CurrentControlSet\Control\Print\Monitors\Internet Print Provider\Ports";

    [StructLayout(LayoutKind.Sequential)]
    private struct PrinterInfo2
    {
        public IntPtr pServerName;
        public IntPtr pPrinterName;
        public IntPtr pShareName;
        public IntPtr pPortName;
        public IntPtr pDriverName;
        public IntPtr pComment;
        public IntPtr pLocation;
        public IntPtr pDevMode;
        public IntPtr pSepFile;
        public IntPtr pPrintProcessor;
        public IntPtr pDatatype;
        public IntPtr pParameters;
        public IntPtr pSecurityDescriptor;
        public uint Attributes;
        public uint Priority;
        public uint DefaultPriority;
        public uint StartTime;
        public uint UntilTime;
        public uint Status;
        public uint cJobs;
        public uint AveragePpm;
    }

    /// <summary>Returns printers sorted for display, optionally including local queues.
    /// <paramref name="alwaysIncludeName"/> is kept in the list even when it is a local queue
    /// and <paramref name="includeLocal"/> is false (used for the default printer).</summary>
    public static List<PrinterInfo> GetPrinters(bool includeLocal, string? alwaysIncludeName = null)
    {
        var always = string.IsNullOrWhiteSpace(alwaysIncludeName) ? null : alwaysIncludeName.Trim();
        var printers = EnumerateAll();
        return printers
            .Where(p => includeLocal || p.IsNetwork ||
                        (always != null && string.Equals(p.Name, always, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(p => p.IsOffline)
            .ThenBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>Returns the Windows default printer name, or null when none is set.</summary>
    public static string? GetSystemDefaultPrinter()
    {
        try
        {
            uint needed = 0;
            NativeMethods.GetDefaultPrinter(null, ref needed);
            if (needed == 0)
            {
                return null;
            }

            var buffer = new StringBuilder((int)needed);
            if (NativeMethods.GetDefaultPrinter(buffer, ref needed))
            {
                var name = buffer.ToString();
                return string.IsNullOrWhiteSpace(name) ? null : name;
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Could not read the Windows default printer: {ex.Message}");
        }
        return null;
    }

    public static List<PrinterInfo> EnumerateAll()
    {
        var result = new List<PrinterInfo>();
        var virtualName = AppPaths.VirtualPrinterName;
        var networkPorts = GetNetworkPorts();

        IntPtr buffer = IntPtr.Zero;
        try
        {
            uint needed = 0;
            uint returned = 0;
            const uint flags = NativeMethods.PrinterEnumLocal | NativeMethods.PrinterEnumConnections;

            NativeMethods.EnumPrinters(flags, null, 2, IntPtr.Zero, 0, out needed, out returned);
            if (needed == 0)
            {
                return result;
            }

            for (var attempt = 0; attempt < 3; attempt++)
            {
                buffer = Marshal.AllocHGlobal((int)needed);
                if (NativeMethods.EnumPrinters(flags, null, 2, buffer, needed, out needed, out returned))
                {
                    break;
                }

                var error = Marshal.GetLastWin32Error();
                Marshal.FreeHGlobal(buffer);
                buffer = IntPtr.Zero;
                if (error != 122) // ERROR_INSUFFICIENT_BUFFER
                {
                    AppLog.Warn($"EnumPrinters failed with Win32 error {error}.");
                    return result;
                }
            }

            if (buffer == IntPtr.Zero)
            {
                return result;
            }

            var structSize = Marshal.SizeOf<PrinterInfo2>();
            for (var i = 0; i < returned; i++)
            {
                var offset = new IntPtr(buffer.ToInt64() + (long)i * structSize);
                var data = Marshal.PtrToStructure<PrinterInfo2>(offset);

                var name = ReadString(data.pPrinterName);
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                var port = ReadString(data.pPortName);
                if (IsVirtualPrinter(name, port, virtualName))
                {
                    continue;
                }

                var server = ReadString(data.pServerName);
                var comment = ReadString(data.pComment);
                var location = ReadString(data.pLocation);
                var driver = ReadString(data.pDriverName);
                var share = ReadString(data.pShareName);
                var printProcessor = ReadString(data.pPrintProcessor);
                var dataType = ReadString(data.pDatatype);
                var parameters = ReadString(data.pParameters);
                var separatorFile = ReadString(data.pSepFile);
                var isNetwork = !string.IsNullOrWhiteSpace(server) ||
                                (data.Attributes & NativeMethods.PrinterAttributeNetwork) != 0 ||
                                IsNetworkPort(port, networkPorts);

                var offline = (data.Attributes & NativeMethods.PrinterAttributeWorkOffline) != 0 ||
                              (data.Status & (NativeMethods.PrinterStatusOffline |
                                              NativeMethods.PrinterStatusServerOffline |
                                              NativeMethods.PrinterStatusServerUnknown)) != 0;

                var (statusText, isReady) = DescribeStatus(data.Status, offline);
                result.Add(new PrinterInfo
                {
                    Name = name,
                    PortName = port,
                    ServerName = string.IsNullOrWhiteSpace(server) ? null : server.Trim(),
                    DriverName = driver.Trim(),
                    ShareName = share.Trim(),
                    Location = location.Trim(),
                    Comment = comment.Trim(),
                    PrintProcessor = printProcessor.Trim(),
                    DataType = dataType.Trim(),
                    Parameters = parameters.Trim(),
                    SeparatorFile = separatorFile.Trim(),
                    IsNetwork = isNetwork,
                    IsOffline = offline,
                    IsReady = isReady,
                    StatusText = statusText,
                    Details = BuildDetails(port, location, comment),
                    Attributes = data.Attributes,
                    StatusCode = data.Status,
                    JobsCount = data.cJobs,
                    AveragePpm = data.AveragePpm,
                    Priority = data.Priority,
                    DefaultPriority = data.DefaultPriority,
                    StartTime = data.StartTime,
                    UntilTime = data.UntilTime
                });
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("Could not enumerate printers.", ex);
        }
        finally
        {
            if (buffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        return result;
    }

    public static bool IsVirtualPrinter(string name, string portName, string? virtualName = null)
    {
        virtualName ??= AppPaths.VirtualPrinterName;
        return string.Equals(portName, AppPaths.VirtualPortName, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(name, virtualName, StringComparison.OrdinalIgnoreCase);
    }

    private static (string Text, bool Ready) DescribeStatus(uint status, bool offline)
    {
        if (offline)
        {
            return ("Офлайн", false);
        }
        if ((status & NativeMethods.PrinterStatusPaused) != 0)
        {
            return ("Пауза", false);
        }
        if ((status & NativeMethods.PrinterStatusPaperJam) != 0)
        {
            return ("Замятие бумаги", false);
        }
        if ((status & NativeMethods.PrinterStatusPaperOut) != 0)
        {
            return ("Нет бумаги", false);
        }
        if ((status & (NativeMethods.PrinterStatusPaperProblem | NativeMethods.PrinterStatusManualFeed)) != 0)
        {
            return ("Проверьте бумагу", false);
        }
        if ((status & NativeMethods.PrinterStatusNoToner) != 0)
        {
            return ("Нет тонера", false);
        }
        if ((status & NativeMethods.PrinterStatusDoorOpen) != 0)
        {
            return ("Открыта крышка", false);
        }
        if ((status & NativeMethods.PrinterStatusOutputBinFull) != 0)
        {
            return ("Лоток заполнен", false);
        }
        if ((status & NativeMethods.PrinterStatusUserIntervention) != 0)
        {
            return ("Нужно внимание", false);
        }
        if ((status & (NativeMethods.PrinterStatusError |
                       NativeMethods.PrinterStatusNotAvailable |
                       NativeMethods.PrinterStatusPendingDeletion)) != 0)
        {
            return ("Недоступен", false);
        }
        if ((status & (NativeMethods.PrinterStatusInitializing |
                       NativeMethods.PrinterStatusWarmingUp)) != 0)
        {
            return ("Подготовка", false);
        }
        return ("Готов", true);
    }

    private static string BuildDetails(string port, string location, string comment)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(port))
        {
            parts.Add($"Порт: {port.Trim()}");
        }
        if (!string.IsNullOrWhiteSpace(location))
        {
            parts.Add(location.Trim());
        }
        if (!string.IsNullOrWhiteSpace(comment))
        {
            parts.Add(comment.Trim());
        }
        if (parts.Count == 0)
        {
            return "Сетевой принтер";
        }

        var text = string.Join("  ·  ", parts);
        return text.Length > 150 ? text[..147] + "…" : text;
    }

    private static string ReadString(IntPtr pointer)
    {
        return pointer == IntPtr.Zero ? string.Empty : (Marshal.PtrToStringUni(pointer) ?? string.Empty);
    }

    private static HashSet<string> GetNetworkPorts()
    {
        var ports = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var keyPath in new[] { TcpIpPortsKey, WsdPortsKey, InternetPrintPortsKey })
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(keyPath);
                if (key == null)
                {
                    continue;
                }
                // Monitors store ports either as subkeys (Standard TCP/IP Port)
                // or as named values (WSD Port, Delphi-style monitors). Read both.
                foreach (var valueName in key.GetValueNames())
                {
                    if (!string.IsNullOrWhiteSpace(valueName))
                    {
                        ports.Add(valueName);
                    }
                }
                foreach (var subKeyName in key.GetSubKeyNames())
                {
                    ports.Add(subKeyName);
                }
            }
            catch
            {
                // An absent or unreadable registry branch only means fewer detected ports.
            }
        }
        return ports;
    }

    private static bool IsNetworkPort(string port, HashSet<string> registryNetworkPorts)
    {
        if (string.IsNullOrWhiteSpace(port))
        {
            return false;
        }
        port = port.Trim();
        if (registryNetworkPorts.Contains(port))
        {
            return true;
        }
        if (port.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return true;
        }
        return port.Contains("://", StringComparison.Ordinal);
    }
}
