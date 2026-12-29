using System.IO;
using System.Text.Json;

namespace VPrintRouter.Models;

public sealed class AppSettings
{
    public const int MinAutoPrintSeconds = 10;
    public const int MaxAutoPrintSeconds = 15;
    public const int DefaultAutoPrintSeconds = 12;

    /// <summary>Printer used for the countdown auto-print and preselected in the chooser.</summary>
    public string? DefaultPrinter { get; set; }

    /// <summary>Whether the countdown auto-print to the default printer is enabled.</summary>
    public bool AutoPrintEnabled { get; set; } = true;

    /// <summary>Seconds to wait for another printer choice before printing to the default printer.</summary>
    public int AutoPrintSeconds { get; set; } = DefaultAutoPrintSeconds;

    /// <summary>"Dark", "Light" or "System" (auto: follows the Windows app theme).</summary>
    public string Theme { get; set; } = Services.ThemeManager.Dark;

    public string? LastPrinter { get; set; }

    /// <summary>Legacy coarse filter used only while <see cref="VisiblePrinters"/> is null.
    /// New settings store the exact per-printer selection and order in VisiblePrinters.</summary>
    public bool ShowLocalPrinters { get; set; } = true;

    /// <summary>Ordered names of printers shown in the chooser (top to bottom).
    /// Null means the legacy behaviour: all printers allowed by ShowLocalPrinters, in default order.
    /// An empty list means no printers are selected.</summary>
    public List<string>? VisiblePrinters { get; set; }

    /// <summary>Custom display names keyed by the real Windows printer name.
    /// Empty or missing entries mean the Windows printer name is shown.</summary>
    public Dictionary<string, string> PrinterDisplayNames { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public int RenderDpi { get; set; } = 200;

    /// <summary>Default paper size of the virtual printer (key from PrintSettingsCatalog).</summary>
    public string PaperSize { get; set; } = PrintSettingsCatalog.DefaultPaperKey;

    /// <summary>Default orientation of the virtual printer: Portrait or Landscape.</summary>
    public string PaperOrientation { get; set; } = PrintSettingsCatalog.Portrait;

    /// <summary>Default duplex mode of the virtual printer: OneSided, TwoSidedLongEdge or TwoSidedShortEdge.</summary>
    public string DuplexMode { get; set; } = PrintSettingsCatalog.OneSided;

    /// <summary>When true, the app does not apply the paper/orientation/duplex defaults
    /// to the virtual printer. Print settings are taken from the source job and
    /// forwarded to the destination printer.</summary>
    public bool PassThroughPrintSettings { get; set; }

    /// <summary>When a job's page size differs from A4, force A4 paper on the target
    /// printer and align the scaled content to the top edge of the sheet.</summary>
    public bool ForceA4ForNonA4Jobs { get; set; }

    /// <summary>Check GitHub releases for a newer version on startup and periodically.</summary>
    public bool AutoUpdateCheck { get; set; } = true;

    /// <summary>When a newer release is found, download, verify and install it automatically.</summary>
    public bool AutoUpdateInstall { get; set; } = true;
}

public static class SettingsService
{
    private static readonly string Folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "VPrintRouter");
    private static readonly string SettingsFile = Path.Combine(Folder, "settings.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static AppSettings Load()
    {
        try
        {
            if (!File.Exists(SettingsFile))
            {
                return new AppSettings();
            }

            var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsFile), JsonOptions)
                           ?? new AppSettings();
            settings.RenderDpi = Math.Clamp(settings.RenderDpi, 100, 400);
            settings.AutoPrintSeconds = Math.Clamp(
                settings.AutoPrintSeconds, AppSettings.MinAutoPrintSeconds, AppSettings.MaxAutoPrintSeconds);
            settings.Theme = Services.ThemeManager.Normalize(settings.Theme);
            settings.PaperSize = PrintSettingsCatalog.NormalizePaper(settings.PaperSize);
            settings.PaperOrientation = PrintSettingsCatalog.NormalizeOrientation(settings.PaperOrientation);
            settings.DuplexMode = PrintSettingsCatalog.NormalizeDuplex(settings.DuplexMode);
            settings.VisiblePrinters = NormalizePrinterList(settings.VisiblePrinters);
            settings.PrinterDisplayNames = Services.PrinterNames.Normalize(settings.PrinterDisplayNames);
            return settings;
        }
        catch (Exception ex)
        {
            Services.AppLog.Warn($"Could not read settings: {ex.Message}");
            return new AppSettings();
        }
    }

    /// <summary>Trims names and removes blanks/duplicates (case-insensitive), preserving order.
    /// Returns null for null so "all printers" stays distinct from an empty selection.</summary>
    public static List<string>? NormalizePrinterList(IEnumerable<string>? names)
    {
        if (names == null)
        {
            return null;
        }

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in names)
        {
            var name = raw?.Trim();
            if (string.IsNullOrEmpty(name) || !seen.Add(name))
            {
                continue;
            }
            result.Add(name);
        }
        return result;
    }

    public static void Save(AppSettings settings)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            settings.PrinterDisplayNames = Services.PrinterNames.Normalize(settings.PrinterDisplayNames);
            var tempFile = SettingsFile + ".tmp";
            File.WriteAllText(tempFile, JsonSerializer.Serialize(settings, JsonOptions));
            File.Move(tempFile, SettingsFile, true);
        }
        catch (Exception ex)
        {
            Services.AppLog.Warn($"Could not save settings: {ex.Message}");
        }
    }
}
