using VPrintRouter.Models;

namespace VPrintRouter.Services;

/// <summary>Applies the user's per-printer visibility selection and menu order.</summary>
public static class PrinterMenuService
{
    /// <summary>Returns the printers from <paramref name="available"/> that are selected for the
    /// chooser, in the configured order. Unknown names are ignored.</summary>
    public static List<PrinterInfo> ApplySelection(IEnumerable<PrinterInfo> available, IEnumerable<string>? orderedNames)
    {
        var result = new List<PrinterInfo>();
        if (orderedNames == null)
        {
            result.AddRange(available);
            return result;
        }

        var pool = available.ToList();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in orderedNames)
        {
            var name = raw?.Trim();
            if (string.IsNullOrEmpty(name) || !used.Add(name))
            {
                continue;
            }

            var match = pool.FirstOrDefault(p =>
                string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
            if (match != null)
            {
                result.Add(match);
            }
        }
        return result;
    }

    /// <summary>Builds the effective menu selection for the current settings without changing them.
    /// Returns the shown printers in menu order and the remaining printers in default order.</summary>
    public static (List<PrinterInfo> Shown, List<PrinterInfo> Hidden) SplitForSettings(
        IReadOnlyList<PrinterInfo> allPrinters, AppSettings settings)
    {
        var all = allPrinters
            .OrderBy(p => p.IsOffline)
            .ThenBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        List<PrinterInfo> shown;
        if (settings.VisiblePrinters != null)
        {
            shown = ApplySelection(all, settings.VisiblePrinters);
        }
        else
        {
            // Legacy behaviour before per-printer selection existed: ShowLocalPrinters was a
            // coarse filter and the default printer was always kept in the list.
            var defaultName = settings.DefaultPrinter;
            shown = all
                .Where(p => settings.ShowLocalPrinters || p.IsNetwork ||
                            (!string.IsNullOrWhiteSpace(defaultName) &&
                             string.Equals(p.Name, defaultName.Trim(), StringComparison.OrdinalIgnoreCase)))
                .ToList();
        }

        var shownNames = new HashSet<string>(shown.Select(p => p.Name), StringComparer.OrdinalIgnoreCase);
        var hidden = all.Where(p => !shownNames.Contains(p.Name)).ToList();
        return (shown, hidden);
    }

    public static bool IsSelected(IEnumerable<PrinterInfo> selected, string printerName)
    {
        return selected.Any(p => string.Equals(p.Name, printerName, StringComparison.OrdinalIgnoreCase));
    }
}
