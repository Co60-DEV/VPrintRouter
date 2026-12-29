namespace VPrintRouter.Models;

/// <summary>Duplex mode requested by the captured job print ticket.</summary>
public enum JobDuplexMode
{
    OneSided,
    TwoSidedLongEdge,
    TwoSidedShortEdge
}

/// <summary>Print settings read from Metadata/Job_PT.xml of the source job.</summary>
public sealed record JobPrintOptions
{
    public string? PaperKeyword { get; init; }

    /// <summary>Short paper name shown in the UI, for example "A5".</summary>
    public string? PaperName { get; init; }

    public int? PaperWidthMicrons { get; init; }

    public int? PaperHeightMicrons { get; init; }

    public bool? Landscape { get; init; }

    public JobDuplexMode? Duplex { get; init; }

    public int? Copies { get; init; }

    /// <summary>PageOutputColor option from the job ticket: Color, Grayscale or Monochrome.</summary>
    public string? OutputColor { get; init; }

    public int? ResolutionX { get; init; }

    public int? ResolutionY { get; init; }

    /// <summary>JobInputBin option from the job ticket, for example AutoSelect or Cassette.</summary>
    public string? InputBin { get; init; }

    public double? PaperWidthInches =>
        PaperWidthMicrons is > 0 ? PaperWidthMicrons.Value / 25400.0 : null;

    public double? PaperHeightInches =>
        PaperHeightMicrons is > 0 ? PaperHeightMicrons.Value / 25400.0 : null;

    public bool HasAny => !string.IsNullOrWhiteSpace(PaperName) ||
                          (PaperWidthMicrons is > 0) ||
                          (PaperHeightMicrons is > 0) ||
                          Landscape.HasValue ||
                          Duplex.HasValue ||
                          Copies is > 0 ||
                          !string.IsNullOrWhiteSpace(OutputColor) ||
                          (ResolutionX is > 0 && ResolutionY is > 0) ||
                          !string.IsNullOrWhiteSpace(InputBin);

    /// <summary>Short Russian summary for the job chooser and logs.
    /// <paramref name="duplexOverride"/> replaces the job ticket's duplex mode when set.</summary>
    public string DescribeRu(JobDuplexMode? duplexOverride = null)
    {
        var parts = new List<string>(5);

        if (!string.IsNullOrWhiteSpace(PaperName))
        {
            parts.Add(PaperName);
        }
        else if (PaperWidthMicrons is > 0 && PaperHeightMicrons is > 0)
        {
            parts.Add($"{PaperWidthMicrons.Value / 1000.0:0.#} × {PaperHeightMicrons.Value / 1000.0:0.#} мм");
        }

        if (Landscape.HasValue)
        {
            parts.Add(Landscape.Value ? "альбомная" : "книжная");
        }

        var duplex = duplexOverride ?? Duplex;
        if (duplex.HasValue)
        {
            parts.Add(GetDuplexDisplayName(duplex.Value));
        }

        if (Copies is > 1)
        {
            parts.Add($"{Copies.Value} {CopiesWord(Copies.Value)}");
        }

        if (IsMonochrome)
        {
            parts.Add("ч/б");
        }

        return string.Join(" · ", parts);
    }

    public static string GetDuplexDisplayName(JobDuplexMode mode) => mode switch
    {
        JobDuplexMode.TwoSidedLongEdge => "двусторонняя (длинный край)",
        JobDuplexMode.TwoSidedShortEdge => "двусторонняя (короткий край)",
        _ => "односторонняя"
    };

    public bool IsMonochrome =>
        string.Equals(OutputColor, "Grayscale", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(OutputColor, "Monochrome", StringComparison.OrdinalIgnoreCase);

    /// <summary>Complete option summary for app.log (not shown in the compact chooser line).</summary>
    public string DescribeForLog()
    {
        var parts = new List<string>();

        if (!string.IsNullOrWhiteSpace(PaperKeyword) || !string.IsNullOrWhiteSpace(PaperName) ||
            PaperWidthMicrons is > 0 || PaperHeightMicrons is > 0)
        {
            var paper = !string.IsNullOrWhiteSpace(PaperKeyword) ? PaperKeyword : PaperName;
            if (PaperWidthMicrons is > 0 && PaperHeightMicrons is > 0)
            {
                paper = (string.IsNullOrWhiteSpace(paper) ? string.Empty : paper + " ") +
                        $"({PaperWidthMicrons.Value / 1000.0:0.#}×{PaperHeightMicrons.Value / 1000.0:0.#} мм)";
            }
            parts.Add("paper=" + (string.IsNullOrWhiteSpace(paper) ? "(unknown)" : paper));
        }

        if (Landscape.HasValue)
        {
            parts.Add("orientation=" + (Landscape.Value ? "Landscape" : "Portrait"));
        }
        if (Duplex.HasValue)
        {
            parts.Add("duplex=" + Duplex.Value);
        }
        if (Copies.HasValue)
        {
            parts.Add("copies=" + Copies.Value);
        }
        if (!string.IsNullOrWhiteSpace(OutputColor))
        {
            parts.Add("color=" + OutputColor);
        }
        if (ResolutionX is > 0 && ResolutionY is > 0)
        {
            parts.Add($"resolution={ResolutionX}x{ResolutionY}");
        }
        if (!string.IsNullOrWhiteSpace(InputBin))
        {
            parts.Add("inputBin=" + InputBin);
        }

        return parts.Count == 0 ? "(none)" : string.Join(", ", parts);
    }

    private static string CopiesWord(int copies)
    {
        var mod100 = copies % 100;
        if (mod100 is >= 11 and <= 14)
        {
            return "копий";
        }
        return (copies % 10) switch
        {
            1 => "копия",
            2 or 3 or 4 => "копии",
            _ => "копий"
        };
    }
}
