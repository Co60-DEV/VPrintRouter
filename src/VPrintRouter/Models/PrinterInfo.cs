namespace VPrintRouter.Models;

public sealed class PrinterInfo
{
    public required string Name { get; init; }
    public required string PortName { get; init; }
    public string? ServerName { get; init; }
    public bool IsNetwork { get; init; }
    public bool IsOffline { get; init; }
    public bool IsReady { get; init; }
    public string StatusText { get; init; } = "Готов";
    public string Details { get; init; } = string.Empty;

    public string KindLabel => IsNetwork ? "Сеть" : "Локальный";

    /// <summary>"Ready", "Warning" or "Offline" — mapped to theme brushes in XAML.</summary>
    public string StatusKind => IsOffline ? "Offline" : (IsReady ? "Ready" : "Warning");
}
