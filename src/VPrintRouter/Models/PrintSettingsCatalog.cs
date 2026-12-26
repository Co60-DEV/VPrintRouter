namespace VPrintRouter.Models;

/// <summary>A paper size exposed by the VPrint Router virtual printer driver.</summary>
public sealed record PaperDefinition(
    string Key,
    string Name,
    string DisplayName,
    string Keyword,
    int WidthMicrons,
    int HeightMicrons)
{
    public double WidthMm => WidthMicrons / 1000.0;

    public double HeightMm => HeightMicrons / 1000.0;
}

/// <summary>A labelled value for orientation or duplex selection.</summary>
public sealed record ChoiceDefinition(string Key, string DisplayName);

/// <summary>
/// Shared catalogue of paper sizes, orientations and duplex modes.  The paper
/// keywords and dimensions match driver/vprinter.gpd and the Print Schema
/// keywords used by Windows print tickets.
/// </summary>
public static class PrintSettingsCatalog
{
    public const string Portrait = "Portrait";
    public const string Landscape = "Landscape";

    public const string OneSided = "OneSided";
    public const string TwoSidedLongEdge = "TwoSidedLongEdge";
    public const string TwoSidedShortEdge = "TwoSidedShortEdge";

    public const string DefaultPaperKey = "A4";

    public static IReadOnlyList<PaperDefinition> Papers { get; } = new[]
    {
        new PaperDefinition("A4", "A4", "A4 (210 × 297 мм)", "ISOA4", 210000, 297000),
        new PaperDefinition("A5", "A5", "A5 (148 × 210 мм)", "ISOA5", 148000, 210000),
        new PaperDefinition("A3", "A3", "A3 (297 × 420 мм)", "ISOA3", 297000, 420000),
        new PaperDefinition("A6", "A6", "A6 (105 × 148 мм)", "ISOA6", 105000, 148000),
        new PaperDefinition("B5", "B5 (JIS)", "B5 (JIS, 182 × 257 мм)", "JISB5", 182000, 257000),
        new PaperDefinition("B4", "B4 (JIS)", "B4 (JIS, 257 × 364 мм)", "JISB4", 257000, 364000),
        new PaperDefinition("Letter", "Letter", "Letter (216 × 279 мм)", "NorthAmericaLetter", 215900, 279400),
        new PaperDefinition("Legal", "Legal", "Legal (216 × 356 мм)", "NorthAmericaLegal", 215900, 355600),
        new PaperDefinition("Executive", "Executive", "Executive (184 × 267 мм)", "NorthAmericaExecutive", 184150, 266700),
        new PaperDefinition("Statement", "Statement", "Statement (140 × 216 мм)", "NorthAmericaStatement", 139700, 215900),
        new PaperDefinition("Tabloid", "Tabloid", "Tabloid (279 × 432 мм)", "NorthAmericaTabloid", 279400, 431800),
    };

    public static IReadOnlyList<ChoiceDefinition> Orientations { get; } = new[]
    {
        new ChoiceDefinition(Portrait, "Книжная"),
        new ChoiceDefinition(Landscape, "Альбомная"),
    };

    public static IReadOnlyList<ChoiceDefinition> DuplexModes { get; } = new[]
    {
        new ChoiceDefinition(OneSided, "Односторонняя"),
        new ChoiceDefinition(TwoSidedLongEdge, "Двусторонняя: переплёт по длинному краю"),
        new ChoiceDefinition(TwoSidedShortEdge, "Двусторонняя: переплёт по короткому краю"),
    };

    public static PaperDefinition GetPaper(string? key) => FindPaper(key) ?? Papers[0];

    public static PaperDefinition? FindPaper(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return null;
        }

        var value = key.Trim();
        return Papers.FirstOrDefault(p =>
            p.Key.Equals(value, StringComparison.OrdinalIgnoreCase) ||
            p.Name.Equals(value, StringComparison.OrdinalIgnoreCase) ||
            p.Keyword.Equals(StripPrefix(value), StringComparison.OrdinalIgnoreCase));
    }

    public static PaperDefinition? FindPaperByKeyword(string? optionName)
    {
        if (string.IsNullOrWhiteSpace(optionName))
        {
            return null;
        }

        var value = StripPrefix(optionName.Trim());
        return Papers.FirstOrDefault(p =>
            p.Keyword.Equals(value, StringComparison.OrdinalIgnoreCase) ||
            p.Key.Equals(value, StringComparison.OrdinalIgnoreCase) ||
            p.Name.Equals(value, StringComparison.OrdinalIgnoreCase));
    }

    public static string NormalizePaper(string? key) => FindPaper(key)?.Key ?? DefaultPaperKey;

    public static string NormalizeOrientation(string? value) =>
        string.Equals(value?.Trim(), Landscape, StringComparison.OrdinalIgnoreCase) ? Landscape : Portrait;

    public static string NormalizeDuplex(string? value)
    {
        var normalized = value?.Trim();
        if (string.Equals(normalized, TwoSidedLongEdge, StringComparison.OrdinalIgnoreCase))
        {
            return TwoSidedLongEdge;
        }
        if (string.Equals(normalized, TwoSidedShortEdge, StringComparison.OrdinalIgnoreCase))
        {
            return TwoSidedShortEdge;
        }
        return OneSided;
    }

    public static string GetPaperDisplayName(string? key) => GetPaper(key).DisplayName;

    public static string GetOrientationDisplayName(string? key)
    {
        var normalized = NormalizeOrientation(key);
        return Orientations.First(item => item.Key == normalized).DisplayName;
    }

    public static string GetDuplexDisplayName(string? key)
    {
        var normalized = NormalizeDuplex(key);
        return DuplexModes.First(item => item.Key == normalized).DisplayName;
    }

    public static JobDuplexMode? ParseJobDuplex(string? keyword)
    {
        var value = StripPrefix(keyword?.Trim() ?? string.Empty);
        if (value.Equals(OneSided, StringComparison.OrdinalIgnoreCase))
        {
            return JobDuplexMode.OneSided;
        }
        if (value.Equals(TwoSidedLongEdge, StringComparison.OrdinalIgnoreCase))
        {
            return JobDuplexMode.TwoSidedLongEdge;
        }
        if (value.Equals(TwoSidedShortEdge, StringComparison.OrdinalIgnoreCase))
        {
            return JobDuplexMode.TwoSidedShortEdge;
        }
        return null;
    }

    /// <summary>Drops an XML namespace prefix such as "psk:" from a print ticket qualified name.</summary>
    public static string StripPrefix(string value)
    {
        var separator = value.LastIndexOf(':');
        return separator >= 0 && separator + 1 < value.Length ? value[(separator + 1)..] : value;
    }
}
