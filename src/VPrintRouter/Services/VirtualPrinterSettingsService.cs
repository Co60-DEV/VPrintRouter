using System.Diagnostics;
using System.IO;
using System.Text;
using System.Xml.Linq;
using VPrintRouter.Models;

namespace VPrintRouter.Services;

public enum VirtualPrinterApplyStatus
{
    Applied,
    Skipped,
    PrinterMissing,
    Failed
}

public sealed record VirtualPrinterApplyResult(VirtualPrinterApplyStatus Status, string Message);

/// <summary>
/// Applies the paper, orientation and duplex defaults to the VPrint Router
/// virtual print queue.  The queue belongs to the current user, so the
/// standard PrintManagement cmdlets can change its default print ticket
/// without elevation.  Existing ticket options are updated in place so that
/// resolution and other driver defaults stay intact.
/// </summary>
public static class VirtualPrinterSettingsService
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    private static readonly string PowerShellExe = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.System),
        @"WindowsPowerShell\v1.0\powershell.exe");

    private static readonly XNamespace Psf = "http://schemas.microsoft.com/windows/2003/08/printing/printschemaframework";
    private static readonly XNamespace Psk = "http://schemas.microsoft.com/windows/2003/08/printing/printschemakeywords";
    private static readonly XNamespace Xsd = "http://www.w3.org/2001/XMLSchema";
    private static readonly XNamespace Xsi = "http://www.w3.org/2001/XMLSchema-instance";

    // Progress records are written to stderr as CLIXML when PowerShell output is
    // redirected; they contain the script text and would pollute the stdout XML.
    private const string ReadTicketScript = @"
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Console]::OutputEncoding = [Text.Encoding]::UTF8
if (-not (Get-Printer -Name $env:VPRINT_PRINTER -ErrorAction SilentlyContinue)) { 'VPRINT_MISSING'; exit 3 }
(Get-PrintConfiguration -PrinterName $env:VPRINT_PRINTER -ErrorAction Stop).PrintTicketXML
";

    private const string WriteTicketScript = @"
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Console]::OutputEncoding = [Text.Encoding]::UTF8
$xml = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($env:VPRINT_TICKET_B64))
Set-PrintConfiguration -PrinterName $env:VPRINT_PRINTER -PrintTicketXml $xml -ErrorAction Stop
'OK'
(Get-PrintConfiguration -PrinterName $env:VPRINT_PRINTER -ErrorAction Stop).PrintTicketXML
";

    public const string PassThroughMessage =
        "Формат и настройки печати не меняются: используются параметры из задания (источника печати) — они передаются целевому принтеру.";

    public static Task<VirtualPrinterApplyResult> ApplyAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        if (settings.PassThroughPrintSettings)
        {
            return Task.FromResult(new VirtualPrinterApplyResult(
                VirtualPrinterApplyStatus.Skipped,
                PassThroughMessage));
        }

        var paper = PrintSettingsCatalog.GetPaper(settings.PaperSize);
        var orientation = PrintSettingsCatalog.NormalizeOrientation(settings.PaperOrientation);
        var duplex = PrintSettingsCatalog.NormalizeDuplex(settings.DuplexMode);
        return ApplyAsync(paper, orientation, duplex, cancellationToken);
    }

    public static async Task<VirtualPrinterApplyResult> ApplyAsync(
        PaperDefinition paper,
        string orientation,
        string duplex,
        CancellationToken cancellationToken = default)
    {
        await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => ApplyCore(paper, orientation, duplex), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Gate.Release();
        }
    }

    private static VirtualPrinterApplyResult ApplyCore(PaperDefinition paper, string orientation, string duplex)
    {
        var printerName = AppPaths.VirtualPrinterName;
        var read = RunPowerShell(
            ReadTicketScript,
            new Dictionary<string, string?> { ["VPRINT_PRINTER"] = printerName });

        if (read.ExitCode == 3 || read.StdOut.TrimStart().StartsWith("VPRINT_MISSING", StringComparison.Ordinal))
        {
            AppLog.Warn($"Virtual printer '{printerName}' was not found; paper defaults were not applied.");
            return new VirtualPrinterApplyResult(
                VirtualPrinterApplyStatus.PrinterMissing,
                $"Виртуальный принтер «{printerName}» не найден в Windows. Параметры сохранены и будут применены после установки или восстановления принтера.");
        }

        if (read.ExitCode != 0)
        {
            AppLog.Warn($"Could not read the default print ticket of '{printerName}': {Compact(read.ErrorText)}");
            return new VirtualPrinterApplyResult(
                VirtualPrinterApplyStatus.Failed,
                "Не удалось прочитать параметры виртуального принтера: " + Compact(read.ErrorText));
        }

        var ticketXml = ExtractTicketXml(read.StdOut) ?? ExtractTicketXml(read.Output);
        if (ticketXml == null)
        {
            AppLog.Warn($"Get-PrintConfiguration returned no print ticket for '{printerName}'.");
            return new VirtualPrinterApplyResult(
                VirtualPrinterApplyStatus.Failed,
                "Windows не вернула шаблон параметров печати виртуального принтера.");
        }

        string updatedXml;
        try
        {
            updatedXml = UpdateTicket(ticketXml, paper, orientation, duplex);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Could not update the virtual printer print ticket: {ex.Message}");
            return new VirtualPrinterApplyResult(
                VirtualPrinterApplyStatus.Failed,
                "Не удалось сформировать параметры печати: " + ex.Message);
        }

        var write = RunPowerShell(
            WriteTicketScript,
            new Dictionary<string, string?>
            {
                ["VPRINT_PRINTER"] = printerName,
                ["VPRINT_TICKET_B64"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(updatedXml))
            });

        if (write.ExitCode != 0 || !write.StdOut.Contains("OK", StringComparison.Ordinal))
        {
            AppLog.Warn($"Could not apply the default print ticket of '{printerName}': {Compact(write.ErrorText)}");
            return new VirtualPrinterApplyResult(
                VirtualPrinterApplyStatus.Failed,
                "Не удалось применить параметры к виртуальному принтеру: " + Compact(write.ErrorText));
        }

        // Set-PrintConfiguration can succeed while silently keeping an unsupported
        // option (for example, an old inbox driver that only knows Letter). The write
        // script reads the ticket back so the user is not told the defaults were
        // applied when they were not.
        var verifyXml = ExtractTicketXml(write.StdOut) ?? ExtractTicketXml(write.Output);
        if (verifyXml == null)
        {
            AppLog.Warn($"Could not read back the default print ticket of '{printerName}' after applying defaults.");
            return new VirtualPrinterApplyResult(
                VirtualPrinterApplyStatus.Failed,
                "Параметры отправлены виртуальному принтеру, но не удалось проверить результат. Перезапустите приложение или переустановите драйвер.");
        }

        var mismatch = FindTicketMismatch(verifyXml, paper, orientation, duplex);
        if (mismatch != null)
        {
            AppLog.Warn(
                $"Virtual printer '{printerName}' did not accept {mismatch}; the installed driver may not expose this option. " +
                $"Requested paper={paper.Key}, orientation={orientation}, duplex={duplex}.");
            return new VirtualPrinterApplyResult(
                VirtualPrinterApplyStatus.Failed,
                "Виртуальный принтер не принял параметр «" + mismatch +
                "»: возможно, установлен старый драйвер или выбранный формат им не поддерживается. Переустановите VPrint Router.");
        }

        AppLog.Info(
            $"Virtual printer '{printerName}' defaults applied: paper={paper.Key}, orientation={orientation}, duplex={duplex}.");
        return new VirtualPrinterApplyResult(
            VirtualPrinterApplyStatus.Applied,
            $"Применено к виртуальному принтеру: {paper.DisplayName}, {PrintSettingsCatalog.GetOrientationDisplayName(orientation).ToLowerInvariant()}, {PrintSettingsCatalog.GetDuplexDisplayName(duplex).ToLowerInvariant()}.");
    }

    /// <summary>Updates only PageMediaSize, PageOrientation and duplex in the ticket XML.</summary>
    public static string UpdateTicket(string ticketXml, PaperDefinition paper, string orientation, string duplex)
    {
        var doc = XDocument.Parse(ticketXml);
        var root = doc.Root ?? throw new InvalidOperationException("Пустой шаблон параметров печати.");
        if (root.Name.LocalName != "PrintTicket")
        {
            throw new InvalidOperationException("Неожиданный корневой элемент шаблона: " + root.Name.LocalName + ".");
        }

        EnsureNamespace(root, "psf", Psf.NamespaceName);
        EnsureNamespace(root, "psk", Psk.NamespaceName);
        EnsureNamespace(root, "xsd", Xsd.NamespaceName);
        EnsureNamespace(root, "xsi", Xsi.NamespaceName);

        var mediaOption = new XElement(Psf + "Option",
            new XAttribute("name", "psk:" + paper.Keyword),
            new XElement(Psf + "ScoredProperty",
                new XAttribute("name", "psk:MediaSizeWidth"),
                new XElement(Psf + "Value",
                    new XAttribute(Xsi + "type", "xsd:integer"),
                    paper.WidthMicrons)),
            new XElement(Psf + "ScoredProperty",
                new XAttribute("name", "psk:MediaSizeHeight"),
                new XElement(Psf + "Value",
                    new XAttribute(Xsi + "type", "xsd:integer"),
                    paper.HeightMicrons)));

        ReplaceFeatureOption(root, "PageMediaSize", mediaOption, "PageOrientation");

        var orientationOption = new XElement(Psf + "Option",
            new XAttribute("name", "psk:" + orientation));
        ReplaceFeatureOption(root, "PageOrientation", orientationOption, "PageResolution");

        var duplexOption = new XElement(Psf + "Option",
            new XAttribute("name", "psk:" + duplex));
        ReplaceFeatureOption(root, "JobDuplexAllDocumentsContiguously", duplexOption, "PageOutputColor");

        return "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" + root.ToString(SaveOptions.DisableFormatting);
    }

    /// <summary>Returns a human-readable name of the first option that the queue did not accept, or null when all match.</summary>
    private static string? FindTicketMismatch(string ticketXml, PaperDefinition paper, string orientation, string duplex)
    {
        XDocument doc;
        try
        {
            doc = XDocument.Parse(ticketXml);
        }
        catch
        {
            return "шаблон параметров печати";
        }

        var root = doc.Root;
        if (root == null)
        {
            return "шаблон параметров печати";
        }

        if (!OptionMatches(root, "PageMediaSize", paper.Keyword))
        {
            return "размер бумаги " + paper.DisplayName;
        }
        if (!OptionMatches(root, "PageOrientation", orientation))
        {
            return "ориентация " + PrintSettingsCatalog.GetOrientationDisplayName(orientation);
        }
        if (!OptionMatches(root, "JobDuplexAllDocumentsContiguously", duplex))
        {
            return "двусторонняя печать " + PrintSettingsCatalog.GetDuplexDisplayName(duplex);
        }
        return null;
    }

    private static bool OptionMatches(XElement root, string featureLocalName, string expectedOption)
    {
        var feature = root.Elements(Psf + "Feature").LastOrDefault(e => IsFeature(e, featureLocalName));
        var option = feature?.Elements(Psf + "Option").LastOrDefault();
        var actual = PrintSettingsCatalog.StripPrefix((string?)option?.Attribute("name") ?? string.Empty);
        return string.Equals(actual, PrintSettingsCatalog.StripPrefix(expectedOption), StringComparison.OrdinalIgnoreCase);
    }

    private static void EnsureNamespace(XElement root, string prefix, string uri)
    {
        if (root.Attributes().Any(a => a.IsNamespaceDeclaration && a.Name.LocalName == prefix))
        {
            return;
        }
        root.SetAttributeValue(XNamespace.Xmlns + prefix, uri);
    }

    private static void ReplaceFeatureOption(XElement root, string featureLocalName, XElement option, string? beforeFeature)
    {
        var feature = root.Elements(Psf + "Feature").FirstOrDefault(e => IsFeature(e, featureLocalName));
        if (feature == null)
        {
            feature = new XElement(Psf + "Feature", new XAttribute("name", "psk:" + featureLocalName));
            var anchor = beforeFeature == null
                ? null
                : root.Elements(Psf + "Feature").FirstOrDefault(e => IsFeature(e, beforeFeature));
            if (anchor != null)
            {
                anchor.AddBeforeSelf(feature);
            }
            else
            {
                root.Add(feature);
            }
        }

        feature.RemoveNodes();
        feature.Add(option);
    }

    private static bool IsFeature(XElement element, string localName) =>
        string.Equals(
            PrintSettingsCatalog.StripPrefix((string?)element.Attribute("name") ?? string.Empty),
            localName,
            StringComparison.OrdinalIgnoreCase);

    private static string? ExtractTicketXml(string output)
    {
        var start = output.IndexOf("<?xml", StringComparison.OrdinalIgnoreCase);
        if (start < 0)
        {
            start = output.IndexOf("<psf:PrintTicket", StringComparison.OrdinalIgnoreCase);
        }
        if (start < 0)
        {
            return null;
        }
        // Cut at the closing ticket element rather than the last '>' so that
        // trailing stderr/CLIXML noise can never become part of the XML.
        const string closeTag = "</psf:PrintTicket>";
        var close = output.IndexOf(closeTag, start, StringComparison.OrdinalIgnoreCase);
        return close > start ? output[start..(close + closeTag.Length)].Trim() : null;
    }

    private static string Compact(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "неизвестная ошибка";
        }
        var compact = string.Join(" ", text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim()));
        return compact.Length > 400 ? compact[..400] + "…" : compact;
    }

    private sealed record PowerShellResult(int ExitCode, string StdOut, string StdErr)
    {
        public string Output => (StdOut + "\n" + StdErr).Trim();
        public string ErrorText => string.IsNullOrWhiteSpace(StdErr) ? StdOut : StdErr;
    }

    private static PowerShellResult RunPowerShell(string script, IDictionary<string, string?> environment)
    {
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var psi = new ProcessStartInfo(PowerShellExe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-EncodedCommand");
        psi.ArgumentList.Add(encoded);
        foreach (var pair in environment)
        {
            psi.Environment[pair.Key] = pair.Value ?? string.Empty;
        }

        try
        {
            using var process = Process.Start(psi)
                ?? throw new InvalidOperationException("Не удалось запустить PowerShell.");
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(20000))
            {
                try { process.Kill(true); } catch { }
                return new PowerShellResult(124, string.Empty, "Превышено время ожидания PowerShell.");
            }
            var stdOut = stdout.GetAwaiter().GetResult().Trim();
            var stdErr = stderr.GetAwaiter().GetResult().Trim();
            return new PowerShellResult(process.ExitCode, stdOut, stdErr);
        }
        catch (Exception ex)
        {
            return new PowerShellResult(1, string.Empty, ex.Message);
        }
    }
}
