using VPrintRouter.Models;

namespace VPrintRouter.Services;

/// <summary>Custom display names for printers. Windows printer names stay unchanged and
/// continue to be used for printing, settings references and logs.</summary>
public static class PrinterNames
{
    public const int MaxDisplayNameLength = 80;

    /// <summary>Trims and collapses whitespace, removes control characters and limits the length.
    /// Returns an empty string for a blank name.</summary>
    public static string NormalizeDisplayName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var filtered = new string(raw.Where(ch => !char.IsControl(ch)).ToArray());
        var parts = filtered.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var normalized = string.Join(" ", parts);
        if (normalized.Length > MaxDisplayNameLength)
        {
            normalized = normalized[..MaxDisplayNameLength].TrimEnd();
        }
        return normalized;
    }

    /// <summary>Returns a clean case-insensitive dictionary without blank names and without
    /// entries that only repeat the Windows printer name.</summary>
    public static Dictionary<string, string> Normalize(Dictionary<string, string>? names)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (names == null)
        {
            return result;
        }

        foreach (var pair in names)
        {
            var printerName = pair.Key?.Trim();
            var displayName = NormalizeDisplayName(pair.Value);
            if (string.IsNullOrEmpty(printerName) ||
                string.IsNullOrEmpty(displayName) ||
                string.Equals(printerName, displayName, StringComparison.OrdinalIgnoreCase) ||
                result.ContainsKey(printerName))
            {
                continue;
            }

            result[printerName] = displayName;
        }

        return result
            .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Returns the custom display name for a printer, or null when the Windows name is used.</summary>
    public static string? GetCustom(AppSettings settings, string printerName)
    {
        var name = printerName?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            return null;
        }

        var map = settings.PrinterDisplayNames;
        if (map == null || map.Count == 0)
        {
            return null;
        }

        foreach (var pair in map)
        {
            if (string.Equals(pair.Key?.Trim(), name, StringComparison.OrdinalIgnoreCase))
            {
                var displayName = NormalizeDisplayName(pair.Value);
                return string.IsNullOrEmpty(displayName) ||
                       string.Equals(displayName, name, StringComparison.OrdinalIgnoreCase)
                    ? null
                    : displayName;
            }
        }
        return null;
    }

    /// <summary>Display name to show for a printer (custom name or the Windows name).</summary>
    public static string Resolve(AppSettings settings, string printerName)
    {
        var custom = GetCustom(settings, printerName);
        return string.IsNullOrEmpty(custom) ? printerName : custom;
    }

    /// <summary>Stores or clears (null/blank/equal to the Windows name) a custom display name.</summary>
    public static void Set(AppSettings settings, string printerName, string? displayName)
    {
        var name = printerName?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            return;
        }

        var normalized = NormalizeDisplayName(displayName);
        if (string.Equals(normalized, name, StringComparison.OrdinalIgnoreCase))
        {
            normalized = string.Empty;
        }

        var map = settings.PrinterDisplayNames ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in map.Keys
                     .Where(key => string.Equals(key?.Trim(), name, StringComparison.OrdinalIgnoreCase))
                     .ToList())
        {
            map.Remove(key);
        }

        if (!string.IsNullOrEmpty(normalized))
        {
            map[name] = normalized;
        }
    }

    /// <summary>Applies the saved custom names to enumerated printers (updates bound tiles in place).</summary>
    public static void Apply(IEnumerable<PrinterInfo> printers, AppSettings settings)
    {
        foreach (var printer in printers)
        {
            printer.SetCustomDisplayName(GetCustom(settings, printer.Name));
        }
    }
}
