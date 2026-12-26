using System.Runtime.InteropServices;
using System.Text;

namespace VPrintRouter.Services;

internal static class NativeMethods
{
    public const uint PrinterEnumLocal = 0x00000002;
    public const uint PrinterEnumConnections = 0x00000004;

    public const uint PrinterAttributeShared = 0x00000008;
    public const uint PrinterAttributeNetwork = 0x00000010;
    public const uint PrinterAttributeLocal = 0x00000040;
    public const uint PrinterAttributeWorkOffline = 0x00000400;

    public const uint PrinterStatusPaused = 0x00000001;
    public const uint PrinterStatusError = 0x00000002;
    public const uint PrinterStatusPendingDeletion = 0x00000004;
    public const uint PrinterStatusPaperJam = 0x00000008;
    public const uint PrinterStatusPaperOut = 0x00000010;
    public const uint PrinterStatusManualFeed = 0x00000020;
    public const uint PrinterStatusPaperProblem = 0x00000040;
    public const uint PrinterStatusOffline = 0x00000080;
    public const uint PrinterStatusOutputBinFull = 0x00000800;
    public const uint PrinterStatusNotAvailable = 0x00001000;
    public const uint PrinterStatusInitializing = 0x00008000;
    public const uint PrinterStatusWarmingUp = 0x00010000;
    public const uint PrinterStatusNoToner = 0x00040000;
    public const uint PrinterStatusUserIntervention = 0x00100000;
    public const uint PrinterStatusOutOfMemory = 0x00200000;
    public const uint PrinterStatusDoorOpen = 0x00400000;
    public const uint PrinterStatusServerUnknown = 0x00800000;
    public const uint PrinterStatusServerOffline = 0x02000000;

    public const int SwShow = 5;
    public const uint SwpNoSize = 0x0001;
    public const uint SwpNoMove = 0x0002;
    public const uint SwpShowWindow = 0x0040;

    public static readonly IntPtr HwndTopmost = new(-1);

    [DllImport("winspool.drv", EntryPoint = "EnumPrintersW", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool EnumPrinters(
        uint flags,
        string? name,
        uint level,
        IntPtr printerEnum,
        uint bufferSize,
        out uint bytesNeeded,
        out uint printersReturned);

    [DllImport("winspool.drv", EntryPoint = "GetDefaultPrinterW", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetDefaultPrinter(StringBuilder? buffer, ref uint size);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetWindowPos(
        IntPtr hWnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool ShowWindow(IntPtr hWnd, int command);

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("kernel32.dll")]
    public static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, [MarshalAs(UnmanagedType.Bool)] bool attach);
}
