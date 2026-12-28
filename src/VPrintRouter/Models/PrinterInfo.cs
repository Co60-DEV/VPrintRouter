using System.ComponentModel;

namespace VPrintRouter.Models;

public sealed class PrinterInfo : INotifyPropertyChanged
{
    private string? _customDisplayName;

    public required string Name { get; init; }
    public required string PortName { get; init; }
    public string? ServerName { get; init; }
    public string DriverName { get; init; } = string.Empty;
    public string ShareName { get; init; } = string.Empty;
    public string Location { get; init; } = string.Empty;
    public string Comment { get; init; } = string.Empty;
    public string PrintProcessor { get; init; } = string.Empty;
    public string DataType { get; init; } = string.Empty;
    public string Parameters { get; init; } = string.Empty;
    public string SeparatorFile { get; init; } = string.Empty;
    public bool IsNetwork { get; init; }
    public bool IsOffline { get; init; }
    public bool IsReady { get; init; }
    public string StatusText { get; init; } = "Готов";
    public string Details { get; init; } = string.Empty;
    public uint Attributes { get; init; }
    public uint StatusCode { get; init; }
    public uint JobsCount { get; init; }
    public uint AveragePpm { get; init; }
    public uint Priority { get; init; }
    public uint DefaultPriority { get; init; }
    public uint StartTime { get; init; }
    public uint UntilTime { get; init; }

    /// <summary>User-defined display name; null means the Windows printer name is shown.</summary>
    public string? CustomDisplayName => _customDisplayName;

    public bool HasCustomDisplayName => !string.IsNullOrWhiteSpace(_customDisplayName);

    /// <summary>Name shown in the chooser, settings and summaries.</summary>
    public string DisplayName =>
        string.IsNullOrWhiteSpace(_customDisplayName) ? Name : _customDisplayName!;

    public string KindLabel => IsNetwork ? "Сеть" : "Локальный";

    /// <summary>"Ready", "Warning" or "Offline" — mapped to theme brushes in XAML.</summary>
    public string StatusKind => IsOffline ? "Offline" : (IsReady ? "Ready" : "Warning");

    /// <summary>Full multi-line printer card shown as a tooltip on printer tiles.</summary>
    public string FullInfo => BuildFullInfo();

    public event PropertyChangedEventHandler? PropertyChanged;

    public void SetCustomDisplayName(string? displayName)
    {
        var normalized = string.IsNullOrWhiteSpace(displayName) ? null : displayName.Trim();
        if (normalized != null && string.Equals(normalized, Name, StringComparison.OrdinalIgnoreCase))
        {
            normalized = null;
        }
        if (string.Equals(_customDisplayName, normalized, StringComparison.Ordinal))
        {
            return;
        }

        _customDisplayName = normalized;
        OnPropertyChanged(nameof(CustomDisplayName));
        OnPropertyChanged(nameof(HasCustomDisplayName));
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(FullInfo));
    }

    private void OnPropertyChanged(string propertyName)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    private string BuildFullInfo()
    {
        var lines = new List<string>
        {
            $"Отображаемое имя: {DisplayName}",
            $"Имя в Windows: {Name}",
            $"Тип: {(IsNetwork ? "Сетевой" : "Локальный")}",
            $"Состояние: {StatusText}",
            $"Драйвер: {OrDash(DriverName)}",
            $"Порт: {OrDash(PortName)}",
            $"Сервер: {OrDash(ServerName)}",
            $"Общий доступ: {OrDash(ShareName)}",
            $"Расположение: {OrDash(Location)}",
            $"Комментарий: {OrDash(Comment)}",
            $"Процессор печати: {OrDash(PrintProcessor)}",
            $"Тип данных: {OrDash(DataType)}",
            $"Параметры: {OrDash(Parameters)}",
            $"Файл разделителя: {OrDash(SeparatorFile)}",
            $"Заданий в очереди: {JobsCount}",
            $"Средняя скорость: {AveragePpm} стр./мин",
            $"Приоритет: {Priority} (по умолчанию {DefaultPriority})",
            $"Доступность: {FormatAvailability(StartTime, UntilTime)}",
            $"Атрибуты: {DescribeAttributes(Attributes)}",
            $"Код состояния: 0x{StatusCode:X8} ({DescribeStatusFlags(StatusCode)})"
        };
        return string.Join(Environment.NewLine, lines);
    }

    private static string OrDash(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "—" : value.Trim();

    private static string FormatAvailability(uint startTime, uint untilTime)
    {
        if (startTime == 0 && untilTime == 0)
        {
            return "круглосуточно";
        }

        return $"с {FormatMinutes(startTime)} до {FormatMinutes(untilTime == 0 ? 24 * 60 : untilTime)}";
    }

    private static string FormatMinutes(uint minutes)
    {
        var clamped = Math.Min(minutes, 24 * 60);
        return $"{clamped / 60:00}:{clamped % 60:00}";
    }

    private static string DescribeAttributes(uint attributes)
    {
        var parts = new List<string>();
        if ((attributes & Services.NativeMethods.PrinterAttributeShared) != 0) parts.Add("общий доступ");
        if ((attributes & Services.NativeMethods.PrinterAttributeNetwork) != 0) parts.Add("сетевой");
        if ((attributes & Services.NativeMethods.PrinterAttributeLocal) != 0) parts.Add("локальный");
        if ((attributes & Services.NativeMethods.PrinterAttributeWorkOffline) != 0) parts.Add("автономная работа");
        return $"0x{attributes:X8} ({string.Join(", ", parts.DefaultIfEmpty("нет флагов"))})";
    }

    private static string DescribeStatusFlags(uint status)
    {
        if (status == 0)
        {
            return "нет флагов";
        }

        var parts = new List<string>();
        void Add(uint flag, string label)
        {
            if ((status & flag) != 0) parts.Add(label);
        }

        Add(Services.NativeMethods.PrinterStatusPaused, "пауза");
        Add(Services.NativeMethods.PrinterStatusError, "ошибка");
        Add(Services.NativeMethods.PrinterStatusPendingDeletion, "удаление");
        Add(Services.NativeMethods.PrinterStatusPaperJam, "замятие бумаги");
        Add(Services.NativeMethods.PrinterStatusPaperOut, "нет бумаги");
        Add(Services.NativeMethods.PrinterStatusManualFeed, "ручная подача");
        Add(Services.NativeMethods.PrinterStatusPaperProblem, "проблема с бумагой");
        Add(Services.NativeMethods.PrinterStatusOffline, "офлайн");
        Add(Services.NativeMethods.PrinterStatusOutputBinFull, "лоток заполнен");
        Add(Services.NativeMethods.PrinterStatusNotAvailable, "недоступен");
        Add(Services.NativeMethods.PrinterStatusInitializing, "инициализация");
        Add(Services.NativeMethods.PrinterStatusWarmingUp, "прогрев");
        Add(Services.NativeMethods.PrinterStatusNoToner, "нет тонера");
        Add(Services.NativeMethods.PrinterStatusUserIntervention, "нужно внимание");
        Add(Services.NativeMethods.PrinterStatusOutOfMemory, "недостаточно памяти");
        Add(Services.NativeMethods.PrinterStatusDoorOpen, "открыта крышка");
        Add(Services.NativeMethods.PrinterStatusServerUnknown, "сервер неизвестен");
        Add(Services.NativeMethods.PrinterStatusServerOffline, "сервер офлайн");
        return parts.Count == 0 ? "неизвестные флаги" : string.Join(", ", parts);
    }
}
