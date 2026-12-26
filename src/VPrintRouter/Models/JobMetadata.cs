using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VPrintRouter.Models;

/// <summary>Descriptor written by VPrintMon.dll next to every captured print job.</summary>
public sealed class JobMetadata
{
    [JsonPropertyName("jobId")]
    public int JobId { get; set; }

    [JsonPropertyName("documentName")]
    public string? DocumentName { get; set; }

    [JsonPropertyName("printerName")]
    public string? PrinterName { get; set; }

    [JsonPropertyName("createdUtc")]
    public DateTimeOffset CreatedUtc { get; set; }

    [JsonIgnore]
    public string SafeDocumentName =>
        string.IsNullOrWhiteSpace(DocumentName) ? "Документ без имени" : DocumentName.Trim();

    public static JobMetadata? TryLoad(string path)
    {
        try
        {
            var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            return JsonSerializer.Deserialize<JobMetadata>(File.ReadAllText(path), options);
        }
        catch (Exception ex)
        {
            Services.AppLog.Warn($"Invalid job metadata '{path}': {ex.Message}");
            return null;
        }
    }
}

public sealed class JobEntry
{
    public required string JobPath { get; init; }
    public required string MetaPath { get; init; }
    public required JobMetadata Metadata { get; init; }
    public required JobInfo Job { get; init; }
}

public sealed record JobInfo(int PageCount, long FileSize, JobPrintOptions? PrintOptions = null)
{
    public string FileSizeText
    {
        get
        {
            if (FileSize < 1024)
            {
                return $"{FileSize} Б";
            }
            if (FileSize < 1024 * 1024)
            {
                return $"{FileSize / 1024.0:0.#} КБ";
            }
            return $"{FileSize / (1024.0 * 1024.0):0.##} МБ";
        }
    }
}
